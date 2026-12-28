using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Threading;
using System.Threading.Tasks;

namespace CloudDock.Core;

internal static class ProcessRunner
{
    public static async Task<(int ExitCode, string StdOut, string StdErr)> RunAsync(
        string fileName, IReadOnlyList<string> arguments, CancellationToken ct = default)
    {
        try
        {
            var psi = new ProcessStartInfo
            {
                FileName = fileName,
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
            };
            foreach (var arg in arguments) psi.ArgumentList.Add(arg);

            using var process = new Process { StartInfo = psi };
            if (!process.Start())
                return (-1, string.Empty, "无法启动进程：" + fileName);
            var stdoutTask = process.StandardOutput.ReadToEndAsync(ct);
            var stderrTask = process.StandardError.ReadToEndAsync(ct);
            await process.WaitForExitAsync(ct).ConfigureAwait(false);
            return (process.ExitCode, await stdoutTask.ConfigureAwait(false), await stderrTask.ConfigureAwait(false));
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            return (-1, string.Empty, ex.Message);
        }
    }

    public static bool ExistsOnPath(string name)
    {
        string? path = Environment.GetEnvironmentVariable("PATH");
        if (string.IsNullOrEmpty(path)) return false;
        foreach (var dir in path.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
        {
            try
            {
                if (File.Exists(Path.Combine(dir, name))) return true;
            }
            catch { }
        }
        return false;
    }
}

/// <summary>Linux backend: davfs2 (mount.davfs) with a per-drive mount folder.</summary>
public sealed class LinuxDavfsMounter : IDavMounter
{
    public string BackendName => "davfs2";

    public static string MountDirectoryFor(string letter) =>
        Path.Combine(AppPaths.MountsDirectory, "davfs2", ConfigStore.NormalizeLetter(letter));

    private static bool UsePkexec => ProcessRunner.ExistsOnPath("pkexec") &&
                                     !string.Equals(Environment.GetEnvironmentVariable("USER"), "root", StringComparison.Ordinal);

    public async Task<IDavMountHandle> MountAsync(WebDavDriveConfig drive, string cacheDirectory, CancellationToken cancellationToken)
    {
        if (string.IsNullOrEmpty(cacheDirectory))
            cacheDirectory = AppPaths.DefaultCacheRoot;

        Directory.CreateDirectory(cacheDirectory);
        string mountPoint = MountDirectoryFor(drive.Letter);
        Directory.CreateDirectory(mountPoint);

        using var client = new WebDavClient(drive.Url, drive.Username, drive.Password);
        WebDavQuota quota;
        try
        {
            quota = await client.ProbeAndGetQuotaAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (WebDavException ex)
        {
            throw new CloudDockException(ex.Message, ex);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            throw new CloudDockException("无法连接到 WebDAV 服务器：" + ex.Message, ex);
        }

        var sizing = VolumeSizing.Resolve(drive, quota);

        var options = new List<string>
        {
            $"uid={Environment.UserName}",
            "file_mode=0666",
            "dir_mode=0777",
            "nosuid",
            "nodev",
        };
        if (!string.IsNullOrEmpty(drive.Username))
        {
            options.Add("username=" + drive.Username);
            options.Add("password=" + drive.Password);
        }

        var args = new List<string>();
        if (UsePkexec) args.Add("pkexec");
        args.Add("mount");
        args.Add("-t");
        args.Add("davfs");
        args.Add(drive.Url);
        args.Add(mountPoint);
        args.Add("-o");
        args.Add(string.Join(",", options));

        var result = await ProcessRunner.RunAsync(args[0], args.GetRange(1, args.Count - 1), cancellationToken).ConfigureAwait(false);
        if (result.ExitCode != 0)
        {
            string detail = string.IsNullOrWhiteSpace(result.StdErr) ? result.StdOut : result.StdErr;
            throw new CloudDockException($"davfs2 挂载失败：{detail.Trim()}");
        }

        return new UnixMountHandle("davfs2", mountPoint, sizing.Total, sizing.Free, sizing.UsedKnown, sizing.Source, isLinux: true);
    }
}

/// <summary>macOS backend: native WebDAV file system (mount_webdav), no extra driver needed.</summary>
public sealed class MacWebDavMounter : IDavMounter
{
    public string BackendName => "mount_webdav";

    public static string MountDirectoryFor(string letter) =>
        Path.Combine(AppPaths.MountsDirectory, "webdav", ConfigStore.NormalizeLetter(letter));

    public async Task<IDavMountHandle> MountAsync(WebDavDriveConfig drive, string cacheDirectory, CancellationToken cancellationToken)
    {
        if (string.IsNullOrEmpty(cacheDirectory))
            cacheDirectory = AppPaths.DefaultCacheRoot;

        Directory.CreateDirectory(cacheDirectory);
        string mountPoint = MountDirectoryFor(drive.Letter);
        Directory.CreateDirectory(mountPoint);

        using var client = new WebDavClient(drive.Url, drive.Username, drive.Password);
        WebDavQuota quota;
        try
        {
            quota = await client.ProbeAndGetQuotaAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (WebDavException ex)
        {
            throw new CloudDockException(ex.Message, ex);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            throw new CloudDockException("无法连接到 WebDAV 服务器：" + ex.Message, ex);
        }

        var sizing = VolumeSizing.Resolve(drive, quota);
        string url = drive.Url.Trim();
        if (!string.IsNullOrEmpty(drive.Username))
        {
            try
            {
                var ub = new UriBuilder(url)
                {
                    UserName = Uri.EscapeDataString(drive.Username),
                    Password = Uri.EscapeDataString(drive.Password),
                };
                url = ub.Uri.AbsoluteUri;
            }
            catch
            {
                // keep the original URL
            }
        }

        string label = drive.Name.Length > 32 ? drive.Name[..32] : drive.Name;
        var result = await ProcessRunner.RunAsync("/sbin/mount_webdav",
            ["-s", "-v", label, url, mountPoint], cancellationToken).ConfigureAwait(false);
        if (result.ExitCode != 0)
        {
            string detail = string.IsNullOrWhiteSpace(result.StdErr) ? result.StdOut : result.StdErr;
            throw new CloudDockException($"mount_webdav 挂载失败：{detail.Trim()}");
        }

        return new UnixMountHandle("mount_webdav", mountPoint, sizing.Total, sizing.Free, sizing.UsedKnown, sizing.Source, isLinux: false);
    }
}

internal sealed class UnixMountHandle : IDavMountHandle
{
    private readonly string _backend;
    private readonly bool _isLinux;
    private int _unmounted;

    public string MountPoint { get; }
    public ulong TotalBytes { get; }
    public ulong FreeBytes { get; }
    public bool UsedKnown { get; }
    public MountSizeSource SizeSource { get; }

    public UnixMountHandle(string backend, string mountPoint, ulong total, ulong free, bool usedKnown, MountSizeSource source, bool isLinux)
    {
        _backend = backend;
        _isLinux = isLinux;
        MountPoint = mountPoint;
        TotalBytes = total;
        FreeBytes = free;
        UsedKnown = usedKnown;
        SizeSource = source;
    }

    public async Task UnmountAsync()
    {
        if (Interlocked.Exchange(ref _unmounted, 1) != 0) return;
        try
        {
            if (_isLinux)
            {
                bool pk = ProcessRunner.ExistsOnPath("pkexec") && Environment.GetEnvironmentVariable("USER") != "root";
                var res = pk
                    ? await ProcessRunner.RunAsync("pkexec", ["umount", MountPoint]).ConfigureAwait(false)
                    : await ProcessRunner.RunAsync("umount", [MountPoint]).ConfigureAwait(false);
                if (res.ExitCode != 0)
                {
                    var alt = await ProcessRunner.RunAsync("fusermount", ["-u", MountPoint]).ConfigureAwait(false);
                    if (alt.ExitCode != 0)
                        Log.Write($"davfs2 unmount failed: {res.StdErr} {alt.StdErr}");
                }
            }
            else
            {
                var res = await ProcessRunner.RunAsync("diskutil", ["unmount", MountPoint]).ConfigureAwait(false);
                if (res.ExitCode != 0)
                {
                    var alt = await ProcessRunner.RunAsync("umount", [MountPoint]).ConfigureAwait(false);
                    if (alt.ExitCode != 0)
                        Log.Write($"mount_webdav unmount failed: {res.StdErr} {alt.StdErr}");
                }
            }
        }
        catch (Exception ex)
        {
            Log.Write($"Unix unmount ({_backend}) error: {ex.Message}");
        }
    }
}
