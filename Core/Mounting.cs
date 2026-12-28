using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace CloudDock.Core;

public enum MountPhase
{
    Unmounted,
    Mounting,
    Mounted,
    Unmounting,
    Failed,
}

public enum MountSizeSource
{
    /// <summary>User supplied a capacity in the drive settings.</summary>
    Manual,

    /// <summary>Capacity was reported by the WebDAV server (RFC 4331 quota).</summary>
    WebDavQuota,

    /// <summary>Server reported no quota; the 1 TB fallback is used.</summary>
    Default1T,
}

public sealed record MountSnapshot(
    string DriveId,
    MountPhase Phase,
    string? MountPoint,
    ulong TotalBytes,
    ulong FreeBytes,
    bool UsedKnown,
    MountSizeSource SizeSource,
    string? Error,
    bool BridgedToInteractiveSession = false)
{
    public static MountSnapshot Unmounted(string driveId) =>
        new(driveId, MountPhase.Unmounted, null, 0, 0, false, MountSizeSource.Default1T, null);

    public bool IsMounted => Phase == MountPhase.Mounted;
    public bool IsBusy => Phase is MountPhase.Mounting or MountPhase.Unmounting;
}

/// <summary>A live mount. UnmountAsync must be idempotent.</summary>
public interface IDavMountHandle
{
    string MountPoint { get; }
    ulong TotalBytes { get; }
    ulong FreeBytes { get; }
    bool UsedKnown { get; }
    MountSizeSource SizeSource { get; }
    bool BridgedToInteractiveSession => false;
    Task UnmountAsync();
}

public interface IDavMounter
{
    /// <summary>Human readable backend name: WinFsp, davfs2, or mount_webdav.</summary>
    string BackendName { get; }

    Task<IDavMountHandle> MountAsync(WebDavDriveConfig drive, string cacheDirectory, CancellationToken cancellationToken);
}

/// <summary>An expected, user-presentable mount failure.</summary>
public sealed class CloudDockException : Exception
{
    public CloudDockException(string message, Exception? inner = null) : base(message, inner) { }
}

public static class VolumeSizing
{
    /// <summary>Fallback capacity when neither the user nor the WebDAV server provides one: 1 TiB.</summary>
    public const ulong DefaultBytes = 1UL << 40;

    public static (ulong Total, ulong Free, bool UsedKnown, MountSizeSource Source) Resolve(WebDavDriveConfig drive, WebDavQuota quota)
    {
        if (drive.SizeBytes is { } manual && manual > 0)
        {
            ulong total = (ulong)manual;
            if (quota.UsedKnown)
            {
                ulong used = Math.Min(quota.UsedBytes, total);
                return (total, total - used, true, MountSizeSource.Manual);
            }
            return (total, total, false, MountSizeSource.Manual);
        }

        if (quota.Detected && quota.TotalBytes > 0)
        {
            ulong total = quota.TotalBytes;
            ulong free = Math.Min(quota.AvailableBytes, total);
            return (total, free, true, MountSizeSource.WebDavQuota);
        }

        return (DefaultBytes, DefaultBytes, false, MountSizeSource.Default1T);
    }
}

#if DEBUG
/// <summary>Debug-only in-memory mounter used to test mount lifecycle UI without OS drivers.</summary>
internal sealed class DebugFakeMounter : IDavMounter
{
    public string BackendName => "DebugFakeMounter";

    public async Task<IDavMountHandle> MountAsync(WebDavDriveConfig drive, string cacheDirectory, CancellationToken cancellationToken)
    {
        await Task.Delay(250, cancellationToken).ConfigureAwait(false);
        try { Directory.CreateDirectory(cacheDirectory); } catch { }
        ulong total = drive.SizeBytes is > 0 ? (ulong)drive.SizeBytes.Value : 32UL << 30;
        ulong free = total / 4 * 3;
        bool usedKnown = true;
        var source = drive.SizeBytes is > 0 ? MountSizeSource.Manual : MountSizeSource.WebDavQuota;
        string mountPoint = OperatingSystem.IsWindows()
            ? ConfigStore.NormalizeLetter(drive.Letter) + ":"
            : Path.Combine(AppPaths.MountsDirectory, "fake", ConfigStore.NormalizeLetter(drive.Letter));
        return new DebugFakeHandle(mountPoint, total, free, usedKnown, source);
    }

    private sealed class DebugFakeHandle : IDavMountHandle
    {
        public string MountPoint { get; }
        public ulong TotalBytes { get; }
        public ulong FreeBytes { get; }
        public bool UsedKnown { get; }
        public MountSizeSource SizeSource { get; }

        public DebugFakeHandle(string mountPoint, ulong total, ulong free, bool usedKnown, MountSizeSource source)
        {
            MountPoint = mountPoint; TotalBytes = total; FreeBytes = free; UsedKnown = usedKnown; SizeSource = source;
        }

        public Task UnmountAsync() => Task.Delay(150);
    }
}
#endif

public static class MounterFactory
{
    public static IDavMounter CreateDefault()
    {
#if DEBUG
        // Debug-only test seam: exercises logon auto-mount and background-close behaviour without a
        // real WebDAV server / WinFsp mount. Never compiled into Release builds.
        if (Environment.GetEnvironmentVariable("CLOUDDOCK_DEBUG_FAKE_MOUNT") == "1")
            return new DebugFakeMounter();
#endif
#if WINDOWS
        return new WinFspMounter();
#else
        if (OperatingSystem.IsWindows())
            return new WinFspMounter();
        if (OperatingSystem.IsMacOS())
            return new MacWebDavMounter();
        return new LinuxDavfsMounter();
#endif
    }
}

/// <summary>Tracks all drive mounts, serializes mount/unmount per drive and exposes snapshots for the UI.</summary>
public sealed class MountService
{
    private readonly object _gate = new();
    private readonly IDavMounter _mounter;
    private readonly Dictionary<string, Entry> _entries = new(StringComparer.Ordinal);

    private sealed class Entry
    {
        public MountSnapshot Snapshot = null!;
        public IDavMountHandle? Handle;
    }

    public event Action? Changed;

    public MountService(IDavMounter mounter)
    {
        _mounter = mounter;
    }

    public IDavMounter Mounter => _mounter;

    public MountSnapshot GetSnapshot(string driveId)
    {
        lock (_gate)
            return _entries.TryGetValue(driveId, out var entry) ? entry.Snapshot : MountSnapshot.Unmounted(driveId);
    }

    public IReadOnlyList<MountSnapshot> GetAll()
    {
        lock (_gate)
            return new List<MountSnapshot>(_entries.Values.Select(e => e.Snapshot));
    }

    public bool IsMountedOrBusy(string driveId)
    {
        lock (_gate)
            return _entries.TryGetValue(driveId, out var entry) &&
                   entry.Snapshot.Phase is MountPhase.Mounting or MountPhase.Mounted or MountPhase.Unmounting;
    }

    /// <summary>True while any drive is mounted or a mount/unmount transition is in flight.</summary>
    public bool HasActiveMounts()
    {
        lock (_gate)
            return _entries.Values.Any(e => e.Snapshot.Phase is MountPhase.Mounting or MountPhase.Mounted or MountPhase.Unmounting);
    }

    public int CountMountedOrBusy()
    {
        lock (_gate)
            return _entries.Values.Count(e => e.Snapshot.Phase is MountPhase.Mounting or MountPhase.Mounted or MountPhase.Unmounting);
    }

    public async Task<MountSnapshot> MountAsync(WebDavDriveConfig drive, string cacheDirectory, CancellationToken cancellationToken = default)
    {
        Entry entry;
        lock (_gate)
        {
            if (_entries.TryGetValue(drive.Id, out var existing) &&
                existing.Snapshot.Phase is MountPhase.Mounting or MountPhase.Mounted or MountPhase.Unmounting)
                return existing.Snapshot;

            entry = new Entry { Snapshot = new MountSnapshot(drive.Id, MountPhase.Mounting, null, 0, 0, false, MountSizeSource.Default1T, null) };
            _entries[drive.Id] = entry;
        }
        RaiseChanged();

        try
        {
            var handle = await _mounter.MountAsync(drive, cacheDirectory, cancellationToken).ConfigureAwait(false);
            lock (_gate)
            {
                entry.Handle = handle;
                entry.Snapshot = new MountSnapshot(
                    drive.Id, MountPhase.Mounted, handle.MountPoint,
                    handle.TotalBytes, handle.FreeBytes, handle.UsedKnown, handle.SizeSource, null)
                {
                    BridgedToInteractiveSession = handle.BridgedToInteractiveSession,
                };
                return entry.Snapshot;
            }
        }
        catch (Exception ex)
        {
            Log.Write($"Mount '{drive.Name}' failed: {ex}");
            string message = ex is CloudDockException ? ex.Message : "挂载失败：" + ex.Message;
            lock (_gate)
            {
                entry.Handle = null;
                entry.Snapshot = new MountSnapshot(
                    drive.Id, MountPhase.Failed, null, 0, 0, false, MountSizeSource.Default1T, message);
                return entry.Snapshot;
            }
        }
        finally
        {
            RaiseChanged();
        }
    }

    public async Task<MountSnapshot> UnmountAsync(string driveId)
    {
        Entry? entry;
        IDavMountHandle? handle = null;
        lock (_gate)
        {
            if (!_entries.TryGetValue(driveId, out entry))
                return MountSnapshot.Unmounted(driveId);

            if (entry.Snapshot.Phase == MountPhase.Failed)
            {
                _entries.Remove(driveId);
                entry = null;
            }
            else if (entry.Snapshot.Phase == MountPhase.Mounted && entry.Handle is not null)
            {
                handle = entry.Handle;
                entry.Snapshot = entry.Snapshot with { Phase = MountPhase.Unmounting, Error = null };
            }
            else
            {
                // Unmounted / Mounting / Unmounting: nothing to do here.
                return entry.Snapshot;
            }
        }

        RaiseChanged();
        if (entry is null || handle is null)
            return MountSnapshot.Unmounted(driveId);

        try
        {
            await handle.UnmountAsync().ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            Log.Write($"Unmount '{driveId}' failed: {ex}");
        }
        lock (_gate)
        {
            entry.Handle = null;
            entry.Snapshot = MountSnapshot.Unmounted(driveId);
            _entries.Remove(driveId);
        }
        RaiseChanged();
        return MountSnapshot.Unmounted(driveId);
    }

    /// <summary>Best-effort unmount of every mounted drive (used on application exit).</summary>
    public async Task ShutdownAsync(TimeSpan timeout)
    {
        var ids = new List<string>();
        lock (_gate)
        {
            foreach (var kv in _entries)
                if (kv.Value.Handle is not null && kv.Value.Snapshot.Phase == MountPhase.Mounted)
                    ids.Add(kv.Key);
        }
        if (ids.Count == 0) return;

        var tasks = new List<Task>();
        foreach (var id in ids)
            tasks.Add(UnmountAsync(id));

        try
        {
            await Task.WhenAny(Task.WhenAll(tasks), Task.Delay(timeout)).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            Log.Write("Shutdown unmount error: " + ex.Message);
        }
    }

    private void RaiseChanged()
    {
        try { Changed?.Invoke(); }
        catch (Exception ex) { Log.Write("MountService.Changed handler error: " + ex.Message); }
    }
}
