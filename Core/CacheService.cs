using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace CloudDock.Core;

public sealed record CacheClearResult(bool Success, long FreedBytes, string Message);

/// <summary>Per-drive cache paths and cleanup helpers.</summary>
public static class CacheService
{
    public static string CacheRoot(ConfigDocument doc) => AppPaths.ResolveCacheRoot(doc.Config.CachePath);

    public static string DriveCacheDirectory(ConfigDocument doc, WebDavDriveConfig drive) =>
        AppPaths.DriveCacheDirectory(CacheRoot(doc), drive.Name, drive.Id);

    public static long GetDirectorySize(string directory)
    {
        try
        {
            if (!Directory.Exists(directory)) return 0;
            long total = 0;
            foreach (string file in Directory.EnumerateFiles(directory, "*", SearchOption.AllDirectories))
            {
                try { total += new FileInfo(file).Length; } catch { }
            }
            return total;
        }
        catch
        {
            return 0;
        }
    }

    public static long GetDriveCacheSize(ConfigDocument doc, WebDavDriveConfig drive) =>
        GetDirectorySize(DriveCacheDirectory(doc, drive));

    /// <summary>Deletes every cached file of one drive. Refuses nothing itself — caller checks mounted state.</summary>
    public static CacheClearResult ClearDirectory(string directory)
    {
        try
        {
            if (!Directory.Exists(directory))
                return new CacheClearResult(true, 0, "缓存目录为空，无需清理。");
            long size = GetDirectorySize(directory);
            foreach (string file in Directory.EnumerateFiles(directory, "*", SearchOption.AllDirectories))
            {
                File.SetAttributes(file, FileAttributes.Normal);
                File.Delete(file);
            }
            foreach (string dir in Directory.EnumerateDirectories(directory, "*", SearchOption.AllDirectories))
            {
                try { Directory.Delete(dir, recursive: true); } catch { }
            }
            // Recreate the "files" folder so the next mount finds the expected layout.
            Directory.CreateDirectory(Path.Combine(directory, "files"));
            return new CacheClearResult(true, size, "缓存已清空。");
        }
        catch (Exception ex)
        {
            Log.Write($"Clear cache '{directory}' failed: {ex.Message}");
            return new CacheClearResult(false, 0, "清空缓存失败（文件可能正被占用）：" + ex.Message);
        }
    }
}

/// <summary>
/// Enforces the configured total cache size limit (default 5 GiB) by deleting the least-recently-used
/// cached file contents across all configured drives. Files currently open/dirty are pinned by the
/// file system and are never evicted.
/// </summary>
public static class CacheLimiter
{
    private static readonly object PolicyGate = new();
    private static readonly object EnforceGate = new();
    private static readonly ConcurrentDictionary<string, int> Pins = new(StringComparer.OrdinalIgnoreCase);

    private static string _cacheRoot = string.Empty;
    private static WebDavDriveConfig[] _drives = [];
    private static long _limitBytes = AppConfig.DefaultCacheLimitBytes;
    private static long _lastNotifyTicks;

    public static long LimitBytes
    {
        get { lock (PolicyGate) return _limitBytes; }
    }

    /// <summary>Updates the active policy from the current configuration.</summary>
    public static void Configure(string cacheRoot, IEnumerable<WebDavDriveConfig> drives, long limitBytes)
    {
        var snapshot = drives.Select(d => new WebDavDriveConfig { Id = d.Id, Name = d.Name, Letter = d.Letter, Url = d.Url }).ToArray();
        lock (PolicyGate)
        {
            _cacheRoot = string.IsNullOrWhiteSpace(cacheRoot) ? AppPaths.DefaultCacheRoot : cacheRoot;
            _drives = snapshot;
            _limitBytes = limitBytes > 0 ? limitBytes : AppConfig.DefaultCacheLimitBytes;
        }
    }

    public static void Pin(string cacheFilePath)
    {
        string key = Normalize(cacheFilePath);
        if (key.Length == 0) return;
        Pins.AddOrUpdate(key, 1, static (_, count) => count + 1);
    }

    public static void Unpin(string cacheFilePath)
    {
        string key = Normalize(cacheFilePath);
        if (key.Length == 0) return;
        while (true)
        {
            if (!Pins.TryGetValue(key, out int count)) return;
            if (count <= 1) { if (Pins.TryRemove(new KeyValuePair<string, int>(key, count))) return; }
            else if (Pins.TryUpdate(key, count - 1, count)) return;
        }
    }

    public static bool IsPinned(string cacheFilePath) => Pins.ContainsKey(Normalize(cacheFilePath));

    /// <summary>Called after new cache content lands on disk; schedules a throttled background trim.</summary>
    public static void NotifyCacheWrite()
    {
        long now = Environment.TickCount64;
        long last = Interlocked.Read(ref _lastNotifyTicks);
        if (now - last < 1500) return;
        if (Interlocked.CompareExchange(ref _lastNotifyTicks, now, last) != last) return;
        _ = Task.Run(() =>
        {
            try { EnforceNow(); }
            catch (Exception ex) { Log.Write("Cache limit enforcement failed: " + ex.Message); }
        });
    }

    /// <summary>Trims cached files immediately until their total size is within the limit. Returns freed bytes.</summary>
    public static long EnforceNow()
    {
        lock (EnforceGate)
        {
            string cacheRoot;
            WebDavDriveConfig[] drives;
            long limit;
            lock (PolicyGate)
            {
                cacheRoot = _cacheRoot;
                drives = _drives;
                limit = _limitBytes;
            }
            if (string.IsNullOrEmpty(cacheRoot) || drives.Length == 0 || limit <= 0)
                return 0;

            var files = new List<(string Path, long Size, DateTime Used)>();
            long total = 0;
            foreach (var drive in drives)
            {
                string filesDir = Path.Combine(AppPaths.DriveCacheDirectory(cacheRoot, drive.Name, drive.Id), "files");
                if (!Directory.Exists(filesDir)) continue;
                IEnumerable<string> paths;
                try { paths = Directory.EnumerateFiles(filesDir, "*.bin", SearchOption.TopDirectoryOnly).ToList(); }
                catch { continue; }
                foreach (string path in paths)
                {
                    try
                    {
                        var info = new FileInfo(path);
                        if (!info.Exists) continue;
                        long size = info.Length;
                        DateTime used = info.LastWriteTimeUtc > info.LastAccessTimeUtc ? info.LastWriteTimeUtc : info.LastAccessTimeUtc;
                        files.Add((info.FullName, size, used));
                        total += size;
                    }
                    catch
                    {
                        // file disappeared or is inaccessible; ignore
                    }
                }
            }
            if (total <= limit) return 0;

            long freed = 0;
            foreach (var entry in files.OrderBy(f => f.Used))
            {
                if (total <= limit) break;
                if (IsPinned(entry.Path)) continue;
                try
                {
                    File.SetAttributes(entry.Path, FileAttributes.Normal);
                    File.Delete(entry.Path);
                    total -= entry.Size;
                    freed += entry.Size;
                }
                catch
                {
                    // in use or already removed; try the next oldest file
                }
            }
            if (freed > 0)
                Log.Write($"Cache limit {limit} bytes: evicted {freed} bytes (remaining {Math.Max(0, total)} bytes).");
            return freed;
        }
    }

    private static string Normalize(string path)
    {
        if (string.IsNullOrWhiteSpace(path)) return string.Empty;
        try { return Path.GetFullPath(path); }
        catch { return path; }
    }
}
