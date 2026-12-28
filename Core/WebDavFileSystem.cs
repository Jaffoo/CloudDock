using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Runtime.Versioning;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using WinFsp.Native;

namespace CloudDock.Core;

/// <summary>
/// WinFsp user-mode file system backed by a WebDAV server with a local write-back cache.
/// Each opened file is cached under the drive's cache directory; writes stay local and are
/// uploaded on flush / handle cleanup. Remote metadata is read live (FileInfoTimeout = 0).
/// </summary>
[SupportedOSPlatform("windows")]
public sealed class WebDavFileSystem : IFileSystem
{
    private const uint AttrReadOnly = 0x01;
    private const uint AttrDirectory = 0x10;
    private const uint AttrArchive = 0x20;
    private const uint AttrNormal = 0x80;

    private readonly WebDavClient _client;
    private readonly string _cacheFilesDir;
    private readonly ulong _totalBytes;
    private readonly ulong _freeBytes;
    private readonly string _label;

    private readonly object _dictLock = new();
    private readonly Dictionary<string, NodeState> _states = new(StringComparer.OrdinalIgnoreCase);
    private readonly uint _volumeSerial;

    public bool SynchronousIo => false;

    public WebDavFileSystem(WebDavClient client, string cacheDirectory, ulong totalBytes, ulong freeBytes, string label)
    {
        _client = client;
        _cacheFilesDir = Path.Combine(cacheDirectory, "files");
        _totalBytes = totalBytes;
        _freeBytes = Math.Min(freeBytes, totalBytes);
        _label = label;
        _volumeSerial = (uint)((totalBytes ^ (totalBytes >> 32) ^ 0x44564D54UL) & 0x7FFFFFFF);
        if (_volumeSerial == 0) _volumeSerial = 0x44564D54;
    }

    private sealed class NodeState
    {
        public readonly string RemotePath;
        public readonly bool IsDirectory;
        public readonly SemaphoreSlim Gate = new(1, 1);
        public string CachePath = string.Empty;
        public long Size;
        public DateTimeOffset Created;
        public DateTimeOffset Modified;
        public DateTimeOffset Accessed;
        public string? ETag;

        /// <summary>Local cache file holds the complete content (downloaded, overwritten or newly created).</summary>
        public bool Ready;

        /// <summary>Local cache differs from the remote server and must be uploaded.</summary>
        public bool Dirty;

        /// <summary>Created locally via CreateFile and not yet uploaded to the server.</summary>
        public bool CreatedHere;

        public bool Deleted;

        /// <summary>Number of open WinFsp handles referencing this state (cache files in use are pinned against eviction).</summary>
        public int HandleCount;

        /// <summary>True while this cache file is registered as pinned in <see cref="CacheLimiter"/>.</summary>
        public bool PinActive;

        /// <summary>Last time a handle was opened on this node (used to prune long-idle state objects).</summary>
        public long LastUsedTicks;

        public NodeState(string remotePath, bool isDirectory, string cachePath)
        {
            RemotePath = remotePath;
            IsDirectory = isDirectory;
            CachePath = cachePath;
        }
    }

    // ───────────────────────── Lifecycle ─────────────────────────

    public int Init(FileSystemHost host)
    {
        Directory.CreateDirectory(_cacheFilesDir);
        host.SectorSize = 4096;
        host.SectorsPerAllocationUnit = 1;
        host.MaxComponentLength = 255;
        host.VolumeCreationTime = (ulong)DateTime.UtcNow.AddDays(-1).ToFileTimeUtc();
        host.VolumeSerialNumber = _volumeSerial;
        host.FileInfoTimeout = 0;
        host.CaseSensitiveSearch = false;
        host.CasePreservedNames = true;
        host.UnicodeOnDisk = true;
        host.PersistentAcls = false;
        host.PostCleanupWhenModifiedOnly = true;
        host.FileSystemName = "NTFS";
        return NtStatus.Success;
    }

    public int GetVolumeInfo(out ulong totalSize, out ulong freeSize, out string volumeLabel)
    {
        totalSize = _totalBytes;
        freeSize = _freeBytes;
        volumeLabel = _label;
        return NtStatus.Success;
    }

    // ───────────────────────── Lookup ─────────────────────────

    public int GetFileSecurityByName(string fileName, out uint fileAttributes, ref byte[]? securityDescriptor)
    {
        securityDescriptor = null;
        fileAttributes = 0;
        string path = WebDavClient.NormalizeRemotePath(fileName);
        if (path == "\\")
        {
            fileAttributes = AttrDirectory;
            return NtStatus.Success;
        }
        try
        {
            bool existsLocal;
            lock (_dictLock) existsLocal = _states.ContainsKey(path) && !_states[path].Deleted;
            if (existsLocal)
            {
                lock (_dictLock)
                {
                    var st = _states[path];
                    fileAttributes = st.IsDirectory ? AttrDirectory : (AttrNormal | AttrArchive);
                }
                return NtStatus.Success;
            }
            var entry = _client.StatAsync(path, CancellationToken.None).GetAwaiter().GetResult();
            if (entry is null) return NtStatus.ObjectNameNotFound;
            fileAttributes = entry.IsDirectory ? AttrDirectory : (AttrNormal | AttrArchive);
            return NtStatus.Success;
        }
        catch (Exception ex)
        {
            return MapException(ex);
        }
    }

    public async ValueTask<CreateResult> CreateFile(
        string fileName, uint createOptions, uint grantedAccess,
        uint fileAttributes, byte[]? securityDescriptor, ulong allocationSize,
        FileOperationInfo info, CancellationToken ct)
    {
        string path = WebDavClient.NormalizeRemotePath(fileName);
        bool isDir = (createOptions & 0x1) != 0;
        try
        {
            if (path == "\\")
                return CreateResult.Error(NtStatus.ObjectNameCollision);

            if (isDir)
            {
                try
                {
                    await _client.MkcolAsync(path, ct).ConfigureAwait(false);
                }
                catch (WebDavException ex) when (ex.StatusCode == 405)
                {
                    return CreateResult.Error(NtStatus.ObjectNameCollision);
                }
                catch (WebDavException ex) when (ex.StatusCode == 409)
                {
                    return CreateResult.Error(NtStatus.ObjectPathNotFound);
                }

                var dirState = new NodeState(path, true, string.Empty)
                {
                    Created = DateTimeOffset.UtcNow,
                    Modified = DateTimeOffset.UtcNow,
                    Accessed = DateTimeOffset.UtcNow,
                };
                PutState(dirState);
                info.Context = dirState;
                info.IsDirectory = true;
                return new CreateResult(NtStatus.Success, MakeFileInfo(dirState));
            }

            // CreateFile is only for genuinely new files; WinFsp opens existing ones through OpenFile.
            var existing = await _client.StatAsync(path, ct).ConfigureAwait(false);
            if (existing is not null)
                return CreateResult.Error(NtStatus.ObjectNameCollision);

            string parent = WebDavClient.GetParent(path);
            if (parent != "\\")
            {
                var parentEntry = await _client.StatAsync(parent, ct).ConfigureAwait(false);
                if (parentEntry is null || !parentEntry.IsDirectory)
                    return CreateResult.Error(NtStatus.ObjectPathNotFound);
            }

            var state = new NodeState(path, false, CachePathFor(path))
            {
                Created = DateTimeOffset.UtcNow,
                Modified = DateTimeOffset.UtcNow,
                Accessed = DateTimeOffset.UtcNow,
                Ready = true,
                Dirty = true,
                CreatedHere = true,
                Size = 0,
                LastUsedTicks = Environment.TickCount64,
            };
            Directory.CreateDirectory(_cacheFilesDir);
            await using (new FileStream(state.CachePath, FileMode.Create, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete))
            {
            }
            UpdatePin(state);
            PutState(state);
            info.Context = state;
            info.IsDirectory = false;
            return new CreateResult(NtStatus.Success, MakeFileInfo(state));
        }
        catch (Exception ex)
        {
            return CreateResult.Error(MapException(ex, ct));
        }
    }

    public async ValueTask<CreateResult> OpenFile(
        string fileName, uint createOptions, uint grantedAccess,
        FileOperationInfo info, CancellationToken ct)
    {
        string path = WebDavClient.NormalizeRemotePath(fileName);
        try
        {
            if (path == "\\")
            {
                var root = GetOrAddRootState();
                info.Context = root;
                info.IsDirectory = true;
                return new CreateResult(NtStatus.Success, MakeFileInfo(root));
            }

            var entry = await _client.StatAsync(path, ct).ConfigureAwait(false);
            if (entry is null)
            {
                NodeState? local;
                lock (_dictLock) _states.TryGetValue(path, out local);
                if (local is null || local.Deleted)
                    return CreateResult.Error(NtStatus.ObjectNameNotFound);
                // Locally created file whose empty PUT hasn't landed yet.
                entry = new WebDavEntry(WebDavClient.GetName(path), path, local.IsDirectory, local.Size, local.Created, local.Modified, local.ETag);
            }

            NodeState state;
            lock (_dictLock)
            {
                if (!_states.TryGetValue(path, out state!))
                {
                    state = new NodeState(path, entry.IsDirectory, entry.IsDirectory ? string.Empty : CachePathFor(path));
                    _states[path] = state;
                }
            }

            lock (_dictLock)
            {
                // Refresh remote metadata for directories and files without pending local writes.
                if (state.IsDirectory)
                {
                    state.Size = 0;
                    state.Created = entry.Created;
                    state.Modified = entry.Modified;
                    state.Accessed = entry.Modified;
                    state.ETag = entry.ETag;
                }
                else if (!state.Dirty && !state.CreatedHere)
                {
                    // A cached copy from an earlier open is stale if the remote file changed meanwhile.
                    if (state.Ready && (state.Size != entry.Size || !string.Equals(state.ETag, entry.ETag, StringComparison.Ordinal)))
                        state.Ready = false;
                    state.Size = entry.Size;
                    state.Created = entry.Created;
                    state.Modified = entry.Modified;
                    state.Accessed = entry.Modified;
                    state.ETag = entry.ETag;
                }
            }

            state.LastUsedTicks = Environment.TickCount64;
            AddHandle(state);
            info.Context = state;
            info.IsDirectory = state.IsDirectory;
            return new CreateResult(NtStatus.Success, MakeFileInfo(state));
        }
        catch (Exception ex)
        {
            return CreateResult.Error(MapException(ex, ct));
        }
    }

    public async ValueTask<FsResult> OverwriteFile(
        uint fileAttributes, bool replaceFileAttributes, ulong allocationSize,
        FileOperationInfo info, CancellationToken ct)
    {
        if (info.Context is not NodeState state || state.IsDirectory)
            return FsResult.Error(NtStatus.InvalidDeviceRequest);
        try
        {
            await state.Gate.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                Directory.CreateDirectory(_cacheFilesDir);
                await using (var fs = new FileStream(state.CachePath, FileMode.Create, FileAccess.ReadWrite, FileShare.ReadWrite | FileShare.Delete, 4096, useAsync: true))
                {
                    await fs.FlushAsync(ct).ConfigureAwait(false);
                }
                state.Size = 0;
                state.Ready = true;
                state.Dirty = true;
                UpdatePin(state);
                state.Modified = DateTimeOffset.UtcNow;
                state.Accessed = state.Modified;
                return FsResult.Success(MakeFileInfo(state));
            }
            finally
            {
                state.Gate.Release();
            }
        }
        catch (Exception ex)
        {
            return FsResult.Error(MapException(ex, ct));
        }
    }

    // ───────────────────────── Read / Write / Flush ─────────────────────────

    public async ValueTask<ReadResult> ReadFile(
        string fileName, Memory<byte> buffer, ulong offset,
        FileOperationInfo info, CancellationToken ct)
    {
        if (info.Context is not NodeState state || state.IsDirectory)
            return ReadResult.Error(NtStatus.InvalidDeviceRequest);
        try
        {
            await state.Gate.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                await EnsureReadyLockedAsync(state, ct).ConfigureAwait(false);
                await using var fs = new FileStream(state.CachePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 4096, FileOptions.Asynchronous | FileOptions.RandomAccess);
                if (offset >= (ulong)fs.Length)
                    return ReadResult.EndOfFile();
                fs.Seek((long)offset, SeekOrigin.Begin);
                int total = 0;
                while (total < buffer.Length)
                {
                    int n = await fs.ReadAsync(buffer[total..], ct).ConfigureAwait(false);
                    if (n <= 0) break;
                    total += n;
                }
                if (total == 0)
                    return ReadResult.EndOfFile();
                return ReadResult.Success((uint)total);
            }
            finally
            {
                state.Gate.Release();
            }
        }
        catch (Exception ex)
        {
            return ReadResult.Error(MapException(ex, ct));
        }
    }

    public async ValueTask<WriteResult> WriteFile(
        string fileName, ReadOnlyMemory<byte> buffer, ulong offset,
        bool writeToEndOfFile, bool constrainedIo,
        FileOperationInfo info, CancellationToken ct)
    {
        if (info.Context is not NodeState state || state.IsDirectory)
            return WriteResult.Error(NtStatus.InvalidDeviceRequest);
        try
        {
            await state.Gate.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                if (!state.Ready && !state.CreatedHere)
                    await EnsureReadyLockedAsync(state, ct).ConfigureAwait(false);

                Directory.CreateDirectory(_cacheFilesDir);
                await using var fs = new FileStream(state.CachePath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.ReadWrite | FileShare.Delete, 4096, FileOptions.Asynchronous);
                long writeOffset = writeToEndOfFile ? fs.Length : (long)offset;
                int writeLength = buffer.Length;

                if (constrainedIo)
                {
                    if (writeOffset >= fs.Length)
                        return WriteResult.Success(0, MakeFileInfo(state));
                    writeLength = (int)Math.Min(writeLength, fs.Length - writeOffset);
                }

                if (writeLength > 0)
                {
                    fs.Seek(writeOffset, SeekOrigin.Begin);
                    await fs.WriteAsync(buffer[..writeLength], ct).ConfigureAwait(false);
                    await fs.FlushAsync(ct).ConfigureAwait(false);
                }
                state.Size = fs.Length;
                state.Ready = true;
                state.Dirty = true;
                UpdatePin(state);
                state.Modified = DateTimeOffset.UtcNow;
                state.Accessed = state.Modified;
                return WriteResult.Success((uint)writeLength, MakeFileInfo(state));
            }
            finally
            {
                state.Gate.Release();
            }
        }
        catch (Exception ex)
        {
            return WriteResult.Error(MapException(ex, ct));
        }
    }

    public async ValueTask<FsResult> FlushFileBuffers(string? fileName, FileOperationInfo info, CancellationToken ct)
    {
        if (info.Context is not NodeState state || state.IsDirectory || !state.Dirty)
            return FsResult.Success();
        try
        {
            await state.Gate.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                await UploadLockedAsync(state, ct).ConfigureAwait(false);
                return FsResult.Success(MakeFileInfo(state));
            }
            finally
            {
                state.Gate.Release();
            }
        }
        catch (Exception ex)
        {
            return FsResult.Error(MapException(ex, ct));
        }
    }

    // ───────────────────────── Metadata ─────────────────────────

    public async ValueTask<FsResult> GetFileInformation(string fileName, FileOperationInfo info, CancellationToken ct)
    {
        if (info.Context is NodeState known)
        {
            if (known.Deleted) return FsResult.Error(NtStatus.ObjectNameNotFound);
            RefreshLocalSize(known);
            return FsResult.Success(MakeFileInfo(known));
        }
        string path = WebDavClient.NormalizeRemotePath(fileName);
        if (path == "\\")
            return FsResult.Success(MakeFileInfo(GetOrAddRootState()));
        try
        {
            var entry = await _client.StatAsync(path, ct).ConfigureAwait(false);
            if (entry is null) return FsResult.Error(NtStatus.ObjectNameNotFound);
            var temporary = new NodeState(path, entry.IsDirectory, string.Empty)
            {
                Size = entry.Size, Created = entry.Created, Modified = entry.Modified, Accessed = entry.Modified, ETag = entry.ETag,
            };
            return FsResult.Success(MakeFileInfo(temporary));
        }
        catch (Exception ex)
        {
            return FsResult.Error(MapException(ex, ct));
        }
    }

    public ValueTask<FsResult> SetFileAttributes(
        string fileName, uint fileAttributes, ulong creationTime, ulong lastAccessTime,
        ulong lastWriteTime, ulong changeTime,
        FileOperationInfo info, CancellationToken ct)
    {
        // WebDAV has no portable attribute/timestamp API (PROPPATCH is server-specific); accept as a no-op.
        if (info.Context is NodeState state && !state.Deleted)
            return new ValueTask<FsResult>(FsResult.Success(MakeFileInfo(state)));
        return GetFileInformation(fileName, info, ct);
    }

    public async ValueTask<FsResult> SetFileSize(
        string fileName, ulong newSize, bool setAllocationSize,
        FileOperationInfo info, CancellationToken ct)
    {
        if (info.Context is not NodeState state || state.IsDirectory)
            return FsResult.Error(NtStatus.InvalidDeviceRequest);
        if (setAllocationSize)
        {
            RefreshLocalSize(state);
            return FsResult.Success(MakeFileInfo(state));
        }
        if (newSize > long.MaxValue)
            return FsResult.Error(NtStatus.DiskFull);
        try
        {
            await state.Gate.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                if (!state.Ready && newSize > 0 && !state.CreatedHere)
                    await EnsureReadyLockedAsync(state, ct).ConfigureAwait(false);
                Directory.CreateDirectory(_cacheFilesDir);
                await using (var fs = new FileStream(state.CachePath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.ReadWrite | FileShare.Delete, 4096, useAsync: true))
                {
                    fs.SetLength((long)newSize);
                    await fs.FlushAsync(ct).ConfigureAwait(false);
                }
                state.Size = (long)newSize;
                state.Ready = true;
                state.Dirty = true;
                UpdatePin(state);
                state.Modified = DateTimeOffset.UtcNow;
                return FsResult.Success(MakeFileInfo(state));
            }
            finally
            {
                state.Gate.Release();
            }
        }
        catch (Exception ex)
        {
            return FsResult.Error(MapException(ex, ct));
        }
    }

    // ───────────────────────── Delete / Move ─────────────────────────

    public async ValueTask<int> CanDelete(string fileName, FileOperationInfo info, CancellationToken ct)
    {
        string path = WebDavClient.NormalizeRemotePath(fileName);
        if (path == "\\") return NtStatus.CannotDelete;
        try
        {
            bool isDir;
            if (info.Context is NodeState state) isDir = state.IsDirectory;
            else
            {
                var entry = await _client.StatAsync(path, ct).ConfigureAwait(false);
                if (entry is null) return NtStatus.ObjectNameNotFound;
                isDir = entry.IsDirectory;
            }
            if (isDir)
            {
                var children = await _client.ListAsync(path, ct).ConfigureAwait(false);
                if (children.Count > 0) return NtStatus.DirectoryNotEmpty;
            }
            return NtStatus.Success;
        }
        catch (Exception ex)
        {
            return MapException(ex, ct);
        }
    }

    public async ValueTask<int> MoveFile(
        string fileName, string newFileName, bool replaceIfExists,
        FileOperationInfo info, CancellationToken ct)
    {
        string source = WebDavClient.NormalizeRemotePath(fileName);
        string destination = WebDavClient.NormalizeRemotePath(newFileName);
        if (source == "\\" || destination == "\\") return NtStatus.AccessDenied;
        try
        {
            if (info.Context is NodeState moving && !moving.IsDirectory && moving.Dirty)
            {
                await moving.Gate.WaitAsync(ct).ConfigureAwait(false);
                try { await UploadLockedAsync(moving, ct).ConfigureAwait(false); }
                finally { moving.Gate.Release(); }
            }

            await _client.MoveAsync(source, destination, replaceIfExists, ct).ConfigureAwait(false);
            MigrateStates(source, destination);
            return NtStatus.Success;
        }
        catch (WebDavException ex) when (ex.StatusCode == 412)
        {
            return NtStatus.ObjectNameCollision;
        }
        catch (WebDavException ex) when (ex.StatusCode == 409)
        {
            return NtStatus.ObjectPathNotFound;
        }
        catch (Exception ex)
        {
            return MapException(ex, ct);
        }
    }

    // ───────────────────────── Cleanup / Close ─────────────────────────

    public void Cleanup(string? fileName, FileOperationInfo info, CleanupFlags flags)
    {
        if (info.Context is not NodeState state) return;

        if (flags.HasFlag(CleanupFlags.Delete))
        {
            if (state.Deleted) return;
            state.Deleted = true;
            state.Gate.Wait();
            try
            {
                if (state.RemotePath != "\\")
                {
                    try
                    {
                        _client.DeleteAsync(state.RemotePath, CancellationToken.None).GetAwaiter().GetResult();
                    }
                    catch (WebDavException ex) when (ex.StatusCode == 404)
                    {
                        // already gone remotely
                    }
                    catch (Exception ex)
                    {
                        Log.Write($"Cleanup delete '{state.RemotePath}' failed: {ex.Message}");
                    }
                }
                RemoveStateTree(state.RemotePath, state.IsDirectory);
            }
            finally
            {
                state.Gate.Release();
            }
            return;
        }

        if (!state.IsDirectory && state.Dirty && !state.Deleted)
        {
            // Cleanup cannot report errors, so flush pending writes synchronously here. Any failure keeps
            // Dirty=true and is logged; FlushFileBuffers would already have surfaced the error to the app.
            state.Gate.Wait();
            try
            {
                UploadLockedAsync(state, CancellationToken.None).GetAwaiter().GetResult();
            }
            catch (Exception ex)
            {
                Log.Write($"Cleanup upload '{state.RemotePath}' failed: {ex.Message}");
            }
            finally
            {
                state.Gate.Release();
            }
        }
    }

    public void Close(FileOperationInfo info)
    {
        if (info.Context is NodeState state)
        {
            state.LastUsedTicks = Environment.TickCount64;
            ReleaseHandle(state);
            if (!state.IsDirectory) PruneIdleStates();
            HandleActivityMonitor.NotifyClosed();
        }
        info.Context = null;
    }

    // ───────────────────────── Directory enumeration ─────────────────────────

    public async ValueTask<ReadDirectoryResult> ReadDirectory(
        string fileName, string? pattern, string? marker,
        nint buffer, uint length,
        FileOperationInfo info, CancellationToken ct)
    {
        string dir = WebDavClient.NormalizeRemotePath(fileName);
        try
        {
            List<WebDavEntry> entries = await _client.ListAsync(dir, ct).ConfigureAwait(false);
            IEnumerable<WebDavEntry> query = entries
                .Where(e => MatchesPattern(e.Name, pattern))
                .OrderBy(e => e.Name, StringComparer.OrdinalIgnoreCase);
            if (!string.IsNullOrEmpty(marker))
                query = query.Where(e => string.Compare(e.Name, marker, StringComparison.OrdinalIgnoreCase) > 0);

            uint bytesTransferred = FillDirectoryBuffer(query.ToList(), buffer, length);
            return ReadDirectoryResult.Success(bytesTransferred);
        }
        catch (Exception ex)
        {
            return ReadDirectoryResult.Error(MapException(ex, ct));
        }
    }

    /// <summary>Synchronous helper (kept out of the async method so the native buffer cannot move).</summary>
    private static unsafe uint FillDirectoryBuffer(List<WebDavEntry> entries, nint buffer, uint length)
    {
        uint bytesTransferred = 0;
        foreach (var entry in entries)
        {
            var dirInfo = new FspDirInfo { FileInfo = MakeEntryInfo(entry) };
            dirInfo.SetFileName(entry.Name);
            if (!WinFspFileSystem.AddDirInfo(&dirInfo, buffer, length, &bytesTransferred))
                return bytesTransferred;
        }
        WinFspFileSystem.EndDirInfo(buffer, length, &bytesTransferred);
        return bytesTransferred;
    }

    public int ExceptionHandler(Exception ex)
    {
        Log.Write("WinFsp callback exception: " + ex);
        return MapException(ex);
    }

    // ───────────────────────── Cache internals ─────────────────────────

    private string CachePathFor(string remotePath)
    {
        byte[] hash = SHA256.HashData(Encoding.UTF8.GetBytes(remotePath));
        return Path.Combine(_cacheFilesDir, Convert.ToHexString(hash.AsSpan(0, 16)).ToLowerInvariant() + ".bin");
    }

    private async Task EnsureReadyLockedAsync(NodeState state, CancellationToken ct)
    {
        if (state.Ready && (File.Exists(state.CachePath) || state.CreatedHere))
            return;
        if (state.IsDirectory)
            throw new InvalidOperationException("Cannot download a directory.");

        Directory.CreateDirectory(_cacheFilesDir);
        string temp = state.CachePath + ".download";
        try
        {
            await _client.DownloadToFileAsync(state.RemotePath, temp, ct).ConfigureAwait(false);
            File.Move(temp, state.CachePath, overwrite: true);
            state.Size = new FileInfo(state.CachePath).Length;
            state.Ready = true;
            state.Dirty = false;
            UpdatePin(state);
            CacheLimiter.NotifyCacheWrite();
        }
        catch
        {
            try { if (File.Exists(temp)) File.Delete(temp); } catch { }
            throw;
        }
    }

    private async Task UploadLockedAsync(NodeState state, CancellationToken ct)
    {
        if (!state.Dirty || state.Deleted) return;
        if (!File.Exists(state.CachePath))
            throw new FileNotFoundException("缓存文件不存在", state.CachePath);
        await _client.UploadFileAsync(state.RemotePath, state.CachePath, ct).ConfigureAwait(false);
        state.Size = new FileInfo(state.CachePath).Length;
        state.Dirty = false;
        state.CreatedHere = false;
        state.Ready = true;
        state.Modified = DateTimeOffset.UtcNow;
        state.Accessed = state.Modified;
        UpdatePin(state);
        CacheLimiter.NotifyCacheWrite();
    }

    // ───────────────────────── Cache pinning (used by CacheLimiter) ─────────────────────────

    /// <summary>Pins the cache file while it has open handles or holds unsynced modifications.</summary>
    private static void UpdatePin(NodeState state)
    {
        if (state.IsDirectory) return;
        lock (state)
        {
            bool shouldPin = !state.Deleted && !string.IsNullOrEmpty(state.CachePath) &&
                             (state.HandleCount > 0 || state.Dirty || state.CreatedHere);
            if (shouldPin && !state.PinActive)
            {
                CacheLimiter.Pin(state.CachePath);
                state.PinActive = true;
            }
            else if (!shouldPin && state.PinActive)
            {
                CacheLimiter.Unpin(state.CachePath);
                state.PinActive = false;
            }
        }
    }

    private static void UnpinState(NodeState state)
    {
        if (state.IsDirectory) return;
        lock (state)
        {
            if (state.PinActive)
            {
                CacheLimiter.Unpin(state.CachePath);
                state.PinActive = false;
            }
        }
    }

    private static void AddHandle(NodeState state)
    {
        if (state.IsDirectory) return;
        lock (state) state.HandleCount++;
        UpdatePin(state);
    }

    private static void ReleaseHandle(NodeState state)
    {
        if (state.IsDirectory) return;
        lock (state)
        {
            if (state.HandleCount > 0) state.HandleCount--;
        }
        UpdatePin(state);
    }

    /// <summary>
    /// Bounds per-file bookkeeping: when more than 1024 file states are known, drop the
    /// least-recently-used closed/clean ones (cache files on disk are kept; the next open simply
    /// revalidates/redownloads). Prevents memory growing without bound when browsing huge trees.
    /// </summary>
    private void PruneIdleStates()
    {
        const int maxStates = 1024;
        lock (_dictLock)
        {
            if (_states.Count <= maxStates) return;
            int removeCount = _states.Count - maxStates;
            var idle = _states
                .Where(kv => kv.Key != "\\" && !kv.Value.IsDirectory && kv.Value.HandleCount == 0 &&
                             !kv.Value.Dirty && !kv.Value.CreatedHere && !kv.Value.Deleted)
                .OrderBy(kv => kv.Value.LastUsedTicks)
                .ToList();
            foreach (var kv in idle)
            {
                if (removeCount-- <= 0) break;
                if (_states.TryGetValue(kv.Key, out var current) && ReferenceEquals(current, kv.Value))
                    _states.Remove(kv.Key);
            }
        }
    }

    private void RefreshLocalSize(NodeState state)
    {
        if (state.IsDirectory) return;
        if ((state.Ready || state.CreatedHere) && File.Exists(state.CachePath))
        {
            try { state.Size = new FileInfo(state.CachePath).Length; } catch { }
        }
    }

    private NodeState GetOrAddRootState()
    {
        lock (_dictLock)
        {
            if (!_states.TryGetValue("\\", out var root))
            {
                root = new NodeState("\\", true, string.Empty)
                {
                    Created = DateTimeOffset.UtcNow.AddDays(-1),
                    Modified = DateTimeOffset.UtcNow,
                    Accessed = DateTimeOffset.UtcNow,
                };
                _states["\\"] = root;
            }
            return root;
        }
    }

    private void PutState(NodeState state)
    {
        lock (_dictLock) _states[state.RemotePath] = state;
    }

    private void RemoveStateTree(string remotePath, bool isDirectory)
    {
        var removed = new List<NodeState>();
        lock (_dictLock)
        {
            if (isDirectory)
            {
                string prefix = remotePath == "\\" ? "\\" : remotePath + "\\";
                foreach (var key in _states.Keys.Where(k => string.Equals(k, remotePath, StringComparison.OrdinalIgnoreCase) ||
                                                             k.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)).ToList())
                {
                    removed.Add(_states[key]);
                    _states.Remove(key);
                }
            }
            else if (_states.Remove(remotePath, out var single))
            {
                removed.Add(single);
            }
        }
        foreach (var st in removed)
        {
            UnpinState(st);
            if (!st.IsDirectory && !string.IsNullOrEmpty(st.CachePath))
            {
                try { if (File.Exists(st.CachePath)) File.Delete(st.CachePath); } catch { }
            }
        }
    }

    private void MigrateStates(string source, string destination)
    {
        var moved = new List<(NodeState State, string OldCache, bool WasPinned)>();
        lock (_dictLock)
        {
            string prefix = source + "\\";
            var keys = _states.Keys.Where(k => string.Equals(k, source, StringComparison.OrdinalIgnoreCase) ||
                                                k.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)).ToList();
            // A replaced destination invalidates its previous cache state.
            if (_states.TryGetValue(destination, out var replaced) && !keys.Contains(replaced.RemotePath, StringComparer.OrdinalIgnoreCase))
            {
                _states.Remove(destination);
                if (!replaced.IsDirectory && !string.IsNullOrEmpty(replaced.CachePath))
                {
                    UnpinState(replaced);
                    try { if (File.Exists(replaced.CachePath)) File.Delete(replaced.CachePath); } catch { }
                }
            }

            foreach (var oldKey in keys)
            {
                var st = _states[oldKey];
                _states.Remove(oldKey);
                string newPath = string.Equals(oldKey, source, StringComparison.OrdinalIgnoreCase)
                    ? destination
                    : destination + oldKey[source.Length..];
                string oldCache = st.CachePath;
                string newCache = st.IsDirectory ? string.Empty : CachePathFor(newPath);
                bool wasPinned;
                lock (st)
                {
                    wasPinned = st.PinActive;
                    st.PinActive = false;
                }
                var replacement = new NodeState(newPath, st.IsDirectory, newCache)
                {
                    Size = st.Size, Created = st.Created, Modified = st.Modified, Accessed = st.Accessed,
                    ETag = st.ETag, Ready = st.Ready, Dirty = st.Dirty, CreatedHere = st.CreatedHere,
                    HandleCount = st.HandleCount,
                };
                _states[newPath] = replacement;
                if (!st.IsDirectory) moved.Add((replacement, oldCache, wasPinned));
            }
        }

        foreach (var (st, oldCache, wasPinned) in moved)
        {
            try
            {
                if (wasPinned && !string.IsNullOrEmpty(oldCache))
                    CacheLimiter.Unpin(oldCache);
                if (!string.IsNullOrEmpty(oldCache) && !string.Equals(oldCache, st.CachePath, StringComparison.OrdinalIgnoreCase) && File.Exists(oldCache))
                    File.Move(oldCache, st.CachePath, overwrite: true);
                else if (!File.Exists(st.CachePath))
                    st.Ready = false;
            }
            catch (Exception ex)
            {
                Log.Write("Cache migrate failed: " + ex.Message);
                st.Ready = false;
            }
            UpdatePin(st);
        }
    }

    // ───────────────────────── FileInfo helpers ─────────────────────────

    private static FspFileInfo MakeFileInfo(NodeState s)
    {
        ulong size = s.IsDirectory ? 0UL : (ulong)Math.Max(0, s.Size);
        ulong alloc = s.IsDirectory ? 0UL : ((size + 4095UL) / 4096UL) * 4096UL;
        return new FspFileInfo
        {
            FileAttributes = s.IsDirectory ? AttrDirectory : (AttrNormal | AttrArchive),
            FileSize = size,
            AllocationSize = alloc,
            CreationTime = ToFileTime(s.Created),
            LastAccessTime = ToFileTime(s.Accessed),
            LastWriteTime = ToFileTime(s.Modified),
            ChangeTime = ToFileTime(s.Modified),
            IndexNumber = IndexFor(s.RemotePath),
            HardLinks = 1,
        };
    }

    private static FspFileInfo MakeEntryInfo(WebDavEntry e)
    {
        ulong size = e.IsDirectory ? 0UL : (ulong)Math.Max(0, e.Size);
        ulong alloc = e.IsDirectory ? 0UL : ((size + 4095UL) / 4096UL) * 4096UL;
        return new FspFileInfo
        {
            FileAttributes = e.IsDirectory ? AttrDirectory : (AttrNormal | AttrArchive),
            FileSize = size,
            AllocationSize = alloc,
            CreationTime = ToFileTime(e.Created),
            LastAccessTime = ToFileTime(e.Modified),
            LastWriteTime = ToFileTime(e.Modified),
            ChangeTime = ToFileTime(e.Modified),
            IndexNumber = IndexFor(e.RemotePath),
            HardLinks = 1,
        };
    }

    private static ulong ToFileTime(DateTimeOffset value)
    {
        try
        {
            if (value.Year < 1601) return 116444736000000000UL;
            return (ulong)value.UtcDateTime.ToFileTimeUtc();
        }
        catch
        {
            return 116444736000000000UL;
        }
    }

    private static ulong IndexFor(string path)
    {
        // FNV-1a 64-bit, stable per path within a mount; never zero.
        ulong hash = 14695981039346656037UL;
        foreach (char c in path.ToUpperInvariant())
        {
            hash ^= c;
            hash *= 1099511628211UL;
        }
        return hash == 0 ? 1 : hash;
    }

    private static bool MatchesPattern(string name, string? pattern)
    {
        if (string.IsNullOrEmpty(pattern) || pattern == "*" || pattern == "*.*" || pattern == "*.*.*")
            return true;
        foreach (char c in pattern)
        {
            if (c != '*' && c != '?' && c != '<' && c != '>' && c != '"') return Wildcard(name, pattern);
        }
        return true; // DOS-style "*.*" / "?" style wildcard matches everything
    }

    private static bool Wildcard(string text, string pattern)
    {
        int ti = 0, pi = 0, star = -1, match = 0;
        while (ti < text.Length)
        {
            if (pi < pattern.Length && (pattern[pi] == '?' || char.ToUpperInvariant(pattern[pi]) == char.ToUpperInvariant(text[ti])))
            {
                ti++; pi++;
            }
            else if (pi < pattern.Length && pattern[pi] == '*')
            {
                star = pi++;
                match = ti;
            }
            else if (star != -1)
            {
                pi = star + 1;
                ti = ++match;
            }
            else return false;
        }
        while (pi < pattern.Length && pattern[pi] == '*') pi++;
        return pi == pattern.Length;
    }

    // ───────────────────────── NTSTATUS mapping ─────────────────────────

    private static int MapException(Exception ex, CancellationToken ct = default)
    {
        if (ex is OperationCanceledException) return NtStatus.Cancelled;
        if (ct.IsCancellationRequested) return NtStatus.Cancelled;
        if (ex is WebDavException wd) return MapWebDavStatus(wd.StatusCode);
        if (ex is UnauthorizedAccessException) return NtStatus.AccessDenied;
        if (ex is FileNotFoundException or DirectoryNotFoundException) return NtStatus.ObjectNameNotFound;
        if (ex is IOException) return NtStatus.UnexpectedIoError;
        if (ex is HttpRequestException) return NtStatus.UnexpectedIoError;
        return NtStatus.UnexpectedIoError;
    }

    private static int MapWebDavStatus(int code) => code switch
    {
        400 => NtStatus.ObjectNameInvalid,
        401 or 403 or 405 => NtStatus.AccessDenied,
        404 or 410 => NtStatus.ObjectNameNotFound,
        409 => NtStatus.ObjectPathNotFound,
        412 => NtStatus.ObjectNameCollision,
        423 => NtStatus.SharingViolation,
        507 => NtStatus.DiskFull,
        _ => NtStatus.UnexpectedIoError,
    };
}
