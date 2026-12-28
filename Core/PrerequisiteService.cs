using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;

namespace CloudDock.Core;

public enum PrerequisiteKind
{
    None,
    WinFsp,
    DavFs2,
}

public sealed record PrerequisiteInfo(
    PrerequisiteKind Kind,
    string Title,
    bool Installed,
    string Detail,
    string InstallCommand,
    string? DownloadUrl,
    bool CanAutoInstall,
    string PlatformNote);

/// <summary>First-run environment checks: WinFsp on Windows, davfs2 on Linux, native on macOS.</summary>
public static class PrerequisiteService
{
    public static PrerequisiteInfo Check()
    {
#if DEBUG
        // Debug-only QA seam to preview the first-run wizard on machines that already have WinFsp.
        if (Environment.GetEnvironmentVariable("CLOUDDOCK_DEBUG_FORCE_MISSING_PREREQ") == "1" && OperatingSystem.IsWindows())
        {
            return new PrerequisiteInfo(
                PrerequisiteKind.WinFsp,
                "WinFsp 文件系统驱动",
                false,
                "未检测到 WinFsp（调试模拟）。安装后需要重新检测（可能需要重启资源管理器或系统）。",
                "winget install --id WinFsp.WinFsp -e --accept-package-agreements --accept-source-agreements",
                "https://winfsp.dev/rel/",
                true,
                "Windows 需要 WinFsp 才能把 WebDAV 挂载为本地盘符（如 Z:）。");
        }
#endif
        if (OperatingSystem.IsWindows())
        {
            bool installed = IsWinFspInstalled(out string detail);
            return new PrerequisiteInfo(
                PrerequisiteKind.WinFsp,
                "WinFsp 文件系统驱动",
                installed,
                detail,
                "winget install --id WinFsp.WinFsp -e --accept-package-agreements --accept-source-agreements",
                "https://winfsp.dev/rel/",
                ProcessRunner.ExistsOnPath("winget") || File.Exists(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Microsoft", "WindowsApps", "winget.exe")),
                "Windows 需要 WinFsp 才能把 WebDAV 挂载为本地盘符（如 Z:）。");
        }

        if (OperatingSystem.IsMacOS())
        {
            return new PrerequisiteInfo(
                PrerequisiteKind.None,
                "macOS 原生 WebDAV",
                true,
                "macOS 自带 mount_webdav，无需安装额外组件。",
                string.Empty,
                null,
                false,
                "macOS 原生支持 WebDAV 挂载。");
        }

        if (OperatingSystem.IsLinux())
        {
            bool installed = IsDavfs2Installed(out string detail);
            var (display, auto, canAuto) = LinuxInstallCommand();
            return new PrerequisiteInfo(
                PrerequisiteKind.DavFs2,
                "davfs2 WebDAV 挂载工具",
                installed,
                detail,
                display,
                null,
                canAuto,
                "Linux 需要 davfs2（以及 FUSE）才能把 WebDAV 挂载为本地目录。");
        }

        return new PrerequisiteInfo(PrerequisiteKind.None, "当前平台", true, "当前平台不需要额外组件。", string.Empty, null, false, string.Empty);
    }

    // ───────────────────────── Windows ─────────────────────────

    private static bool IsWinFspInstalled(out string detail)
    {
        try
        {
            string? installDir = ReadWinFspInstallDir();
            if (!string.IsNullOrWhiteSpace(installDir))
            {
                string dll = Path.Combine(installDir, "bin", "winfsp-x64.dll");
                if (File.Exists(dll))
                {
                    detail = "已检测到 WinFsp：" + installDir;
                    return true;
                }
                // 32-bit Windows / ARM64 layouts
                string? sibling = Path.GetDirectoryName(dll.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
                if (!string.IsNullOrEmpty(sibling) && Directory.Exists(sibling))
                {
                    detail = "已检测到 WinFsp：" + installDir;
                    return true;
                }
            }

            string pf86 = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86);
            if (!string.IsNullOrEmpty(pf86))
            {
                string dll = Path.Combine(pf86, "WinFsp", "bin", "winfsp-x64.dll");
                if (File.Exists(dll))
                {
                    detail = "已检测到 WinFsp：" + Path.Combine(pf86, "WinFsp");
                    return true;
                }
            }
        }
        catch (Exception ex)
        {
            Log.Write("WinFsp detection error: " + ex.Message);
        }
        detail = "未检测到 WinFsp。安装后需要重新检测（可能需要重启资源管理器或系统）。";
        return false;
    }

    private static string? ReadWinFspInstallDir()
    {
        if (!OperatingSystem.IsWindows()) return null;
        foreach (string key in new[] { @"SOFTWARE\WOW6432Node\WinFsp", @"SOFTWARE\WinFsp" })
        {
            try
            {
                using var baseKey = Microsoft.Win32.RegistryKey.OpenBaseKey(Microsoft.Win32.RegistryHive.LocalMachine, Microsoft.Win32.RegistryView.Registry64);
                using var sub = baseKey.OpenSubKey(key);
                if (sub?.GetValue("InstallDir") is string dir && !string.IsNullOrWhiteSpace(dir))
                    return dir;
            }
            catch
            {
                // try next key
            }
            try
            {
                using var baseKey = Microsoft.Win32.RegistryKey.OpenBaseKey(Microsoft.Win32.RegistryHive.LocalMachine, Microsoft.Win32.RegistryView.Registry32);
                using var sub = baseKey.OpenSubKey(key);
                if (sub?.GetValue("InstallDir") is string dir && !string.IsNullOrWhiteSpace(dir))
                    return dir;
            }
            catch
            {
                // try next key
            }
        }
        return null;
    }

    // ───────────────────────── Linux ─────────────────────────

    private static bool IsDavfs2Installed(out string detail)
    {
        string[] candidates = ["/sbin/mount.davfs", "/usr/sbin/mount.davfs", "/usr/bin/mount.davfs", "/bin/mount.davfs"];
        foreach (string c in candidates)
        {
            if (File.Exists(c))
            {
                detail = "已检测到 davfs2：" + c;
                return true;
            }
        }
        if (ProcessRunner.ExistsOnPath("mount.davfs"))
        {
            detail = "已检测到 davfs2（PATH 中的 mount.davfs）。";
            return true;
        }
        detail = "未检测到 davfs2。安装后需要重新检测；部分发行版需要将用户加入 network 组或将 /etc/davfs2/secrets 配置为可读。";
        return false;
    }

    private static (string Display, string AutoCommand, bool CanAuto) LinuxInstallCommand()
    {
        string id = string.Empty, like = string.Empty;
        try
        {
            if (File.Exists("/etc/os-release"))
            {
                foreach (string line in File.ReadAllLines("/etc/os-release"))
                {
                    if (line.StartsWith("ID=", StringComparison.Ordinal)) id = line[3..].Trim().Trim('"').ToLowerInvariant();
                    else if (line.StartsWith("ID_LIKE=", StringComparison.Ordinal)) like = line[8..].Trim().Trim('"').ToLowerInvariant();
                }
            }
        }
        catch { }

        string family = id + " " + like;
        string install;
        if (family.Contains("debian") || family.Contains("ubuntu") || family.Contains("mint"))
            install = "apt-get install -y davfs2";
        else if (family.Contains("fedora") || family.Contains("rhel") || family.Contains("centos"))
            install = "dnf install -y davfs2";
        else if (family.Contains("arch") || family.Contains("manjaro"))
            install = "pacman -S --noconfirm davfs2";
        else if (family.Contains("suse"))
            install = "zypper --non-interactive install davfs2";
        else
            install = "apt-get install -y davfs2";

        bool canAuto = ProcessRunner.ExistsOnPath("pkexec");
        return ("sudo " + install, install, canAuto);
    }

    // ───────────────────────── Install ─────────────────────────

    public static async Task<(bool Success, string Output)> InstallAsync(CancellationToken ct = default)
    {
        if (OperatingSystem.IsWindows())
        {
            string winget = ProcessRunner.ExistsOnPath("winget") ? "winget" : Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Microsoft", "WindowsApps", "winget.exe");
            var res = await ProcessRunner.RunAsync(winget,
            [
                "install", "--id", "WinFsp.WinFsp", "-e",
                "--accept-package-agreements", "--accept-source-agreements", "--disable-interactivity",
            ], ct).ConfigureAwait(false);
            string output = (res.StdOut + "\n" + res.StdErr).Trim();
            return (res.ExitCode == 0, string.IsNullOrWhiteSpace(output) ? $"退出代码 {res.ExitCode}" : output);
        }

        if (OperatingSystem.IsLinux())
        {
            var (_, autoCommand, canAuto) = LinuxInstallCommand();
            if (!canAuto)
                return (false, "未找到 pkexec。请在终端中手动执行安装命令。");
            var res = await ProcessRunner.RunAsync("pkexec", ["sh", "-c", autoCommand], ct).ConfigureAwait(false);
            string output = (res.StdOut + "\n" + res.StdErr).Trim();
            return (res.ExitCode == 0, string.IsNullOrWhiteSpace(output) ? $"退出代码 {res.ExitCode}" : output);
        }

        return (true, "当前平台无需安装。");
    }
}
