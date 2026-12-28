using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace CloudDock.Core;

public enum UpdateAssetKind
{
    None,
    InstallerExe,
    InstallerMsi,
    PortableZip,
    SingleExe,
}

/// <summary>Result of checking the latest GitHub release.</summary>
public sealed record UpdateInfo
{
    public static UpdateInfo None { get; } = new();

    public bool HasUpdate { get; init; }
    public bool CheckSucceeded { get; init; }
    public string CurrentVersion { get; init; } = string.Empty;
    public string LatestVersion { get; init; } = string.Empty;
    public string TagName { get; init; } = string.Empty;
    public string ReleaseName { get; init; } = string.Empty;
    public string ReleaseUrl { get; init; } = string.Empty;
    public string ReleaseNotes { get; init; } = string.Empty;
    public string PublishedAt { get; init; } = string.Empty;
    public string Message { get; init; } = string.Empty;

    public string AssetName { get; init; } = string.Empty;
    public string AssetUrl { get; init; } = string.Empty;
    public long AssetSize { get; init; }
    public UpdateAssetKind AssetKind { get; init; } = UpdateAssetKind.None;
    public bool CanAutoInstall => HasUpdate && AssetKind != UpdateAssetKind.None && !string.IsNullOrEmpty(AssetUrl);
}

public sealed record UpdateDownloadResult(bool Success, bool LauncherStarted, string Message);

/// <summary>
/// Checks GitHub Releases (Jaffoo/CloudDock) for a newer version and performs a self-update on Windows:
/// installers are run silently, portable zips are extracted and synced, single-file exes are replaced.
/// A small cmd helper waits for this process to exit, applies the update and relaunches CloudDock.
/// </summary>
public static class UpdateService
{
    public const string GitHubOwner = "Jaffoo";
    public const string GitHubRepo = "CloudDock";
    public const string GitHubUrl = "https://github.com/Jaffoo/CloudDock";
    public const string ReleasesUrl = "https://github.com/Jaffoo/CloudDock/releases";
    public const string ReleasesApiUrl = "https://api.github.com/repos/Jaffoo/CloudDock/releases/latest";
    public const string ReleasesListApiUrl = "https://api.github.com/repos/Jaffoo/CloudDock/releases?per_page=1";
    public const string DeveloperName = "Jaffoo";
    public const string DeveloperUrl = "https://github.com/Jaffoo";

    private static readonly Lazy<HttpClient> SharedHttp = new(CreateHttpClient);

    private static HttpClient CreateHttpClient()
    {
        var handler = new SocketsHttpHandler
        {
            AutomaticDecompression = DecompressionMethods.GZip | DecompressionMethods.Deflate,
            ConnectTimeout = TimeSpan.FromSeconds(15),
            PooledConnectionLifetime = TimeSpan.FromMinutes(5),
        };
        var client = new HttpClient(handler) { Timeout = TimeSpan.FromMinutes(10) };
        client.DefaultRequestHeaders.UserAgent.ParseAdd("CloudDock/" + AppPaths.AppVersion);
        client.DefaultRequestHeaders.Accept.Add(new MediaTypeWithQualityHeaderValue("application/vnd.github+json"));
        return client;
    }

    // ───────────────────────── Check ─────────────────────────

    public static async Task<UpdateInfo> CheckForUpdatesAsync(string currentVersion, CancellationToken ct = default)
    {
        try
        {
            using var response = await SharedHttp.Value.GetAsync(ReleasesApiUrl, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
            if (response.StatusCode == HttpStatusCode.NotFound)
            {
                // No /releases/latest means no published release yet (drafts/prereleases are not "latest").
                return new UpdateInfo
                {
                    CheckSucceeded = true,
                    CurrentVersion = currentVersion,
                    Message = "GitHub 仓库尚未发布任何正式 Release。",
                };
            }
            if (!response.IsSuccessStatusCode)
            {
                int code = (int)response.StatusCode;
                string hint = code == 403 || code == 429
                    ? "GitHub API 请求受限（可能触发了未登录访问的频率限制），请稍后再试或直接打开发布页查看。"
                    : $"GitHub 返回错误（HTTP {code}），请稍后再试。";
                return new UpdateInfo { CurrentVersion = currentVersion, Message = hint };
            }

            string json = await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
            var info = ParseRelease(json, currentVersion);
            return info;
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            return new UpdateInfo { CurrentVersion = currentVersion, Message = "检查更新超时，请检查网络连接后重试。" };
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            return new UpdateInfo { CurrentVersion = currentVersion, Message = "检查更新失败：" + ex.Message };
        }
    }

    private static UpdateInfo ParseRelease(string json, string currentVersion)
    {
        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;
        string tag = GetString(root, "tag_name");
        string latest = NormalizeVersion(tag);
        string name = GetString(root, "name");
        string body = GetString(root, "body");
        string htmlUrl = GetString(root, "html_url");
        string publishedAt = GetString(root, "published_at");
        bool prerelease = root.TryGetProperty("prerelease", out var pre) && pre.ValueKind == JsonValueKind.True;
        bool draft = root.TryGetProperty("draft", out var dr) && dr.ValueKind == JsonValueKind.True;

        if (draft || latest.Length == 0)
        {
            return new UpdateInfo { CheckSucceeded = true, CurrentVersion = currentVersion, Message = "GitHub 仓库尚未发布任何正式 Release。" };
        }
        if (!TryParseVersion(NormalizeVersion(currentVersion), out var current) || !TryParseVersion(latest, out var candidate))
        {
            return new UpdateInfo
            {
                CheckSucceeded = true,
                CurrentVersion = currentVersion,
                LatestVersion = latest,
                TagName = tag,
                Message = $"无法比较版本号（当前 {currentVersion}，最新 {tag}），请打开发布页查看。",
            };
        }

        bool hasUpdate = !prerelease && candidate > current;
        var assets = new List<UpdateAsset>();
        if (root.TryGetProperty("assets", out var assetsElement) && assetsElement.ValueKind == JsonValueKind.Array)
        {
            foreach (var asset in assetsElement.EnumerateArray())
            {
                string assetName = GetString(asset, "name");
                string url = GetString(asset, "browser_download_url");
                long size = asset.TryGetProperty("size", out var sz) && sz.TryGetInt64(out long s) ? s : 0;
                if (assetName.Length > 0 && url.Length > 0)
                    assets.Add(new UpdateAsset(assetName, url, size));
            }
        }
        var selected = hasUpdate && OperatingSystem.IsWindows() ? SelectAsset(assets) : null;

        return new UpdateInfo
        {
            CheckSucceeded = true,
            HasUpdate = hasUpdate,
            CurrentVersion = currentVersion,
            LatestVersion = latest,
            TagName = tag,
            ReleaseName = name,
            ReleaseUrl = string.IsNullOrEmpty(htmlUrl) ? ReleasesUrl : htmlUrl,
            ReleaseNotes = body ?? string.Empty,
            PublishedAt = publishedAt,
            AssetName = selected?.Name ?? string.Empty,
            AssetUrl = selected?.Url ?? string.Empty,
            AssetSize = selected?.Size ?? 0,
            AssetKind = selected?.Kind ?? UpdateAssetKind.None,
            Message = hasUpdate
                ? "发现新版本。"
                : (prerelease && candidate > current ? "最新 Release 为预发布版本，已跳过。" : "当前已是最新版本。"),
        };
    }

    private static string GetString(JsonElement element, string name) =>
        element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString() ?? string.Empty
            : string.Empty;

    // ───────────────────────── Version helpers ─────────────────────────

    public static string NormalizeVersion(string? version)
    {
        string text = (version ?? string.Empty).Trim();
        if (text.StartsWith('v') || text.StartsWith('V')) text = text[1..];
        // Strip pre-release / build metadata for numeric comparison.
        int cut = text.IndexOfAny(['-', '+']);
        if (cut >= 0) text = text[..cut];
        return text.Trim();
    }

    public static bool TryParseVersion(string? text, out Version version)
    {
        version = new Version(0, 0, 0, 0);
        string normalized = NormalizeVersion(text);
        if (normalized.Length == 0) return false;
        if (!Version.TryParse(normalized, out var parsed)) return false;
        version = new Version(
            Math.Max(0, parsed.Major),
            Math.Max(0, parsed.Minor),
            Math.Max(0, parsed.Build),
            Math.Max(0, parsed.Revision));
        return true;
    }

    /// <summary>True when <paramref name="latest"/> is a strictly newer numeric version than <paramref name="current"/>.</summary>
    public static bool IsNewerVersion(string? current, string? latest) =>
        TryParseVersion(current, out var c) && TryParseVersion(latest, out var l) && l > c;

    // ───────────────────────── Asset selection ─────────────────────────

    private sealed record UpdateAsset(string Name, string Url, long Size, UpdateAssetKind Kind = UpdateAssetKind.None);

    private static UpdateAsset? SelectAsset(List<(string Name, string Url, long Size)> source)
    {
        // First adapt to the internal record shape.
        var candidates = source.Select(a => new UpdateAsset(a.Name, a.Url, a.Size)).ToList();
        return SelectAsset(candidates);
    }

    private static UpdateAsset? SelectAsset(List<UpdateAsset> assets)
    {
        string arch = RuntimeInformation.ProcessArchitecture switch
        {
            Architecture.Arm64 => "arm64",
            Architecture.X64 => "x64",
            Architecture.X86 => "x86",
            _ => "x64",
        };
        UpdateAsset? best = null;
        int bestScore = int.MinValue;

        foreach (var asset in assets)
        {
            string name = asset.Name;
            string lower = name.ToLowerInvariant();
            if (lower.EndsWith(".sha256") || lower.EndsWith(".sha512") || lower.EndsWith(".txt") ||
                lower.EndsWith(".json") || lower.EndsWith(".pdb") || lower.EndsWith(".blockmap") ||
                lower.EndsWith(".sig") || lower.EndsWith(".asc") || lower.EndsWith(".md5"))
                continue;
            // Skip obvious other-platform artifacts.
            if (lower.Contains("linux") || lower.Contains("osx") || lower.Contains("macos") || lower.Contains("darwin") ||
                lower.Contains("maczip") || lower.Contains("dmg") || lower.Contains("appimage"))
                continue;

            UpdateAssetKind kind;
            int score = 0;
            bool isExe = lower.EndsWith(".exe");
            bool isMsi = lower.EndsWith(".msi");
            bool isZip = lower.EndsWith(".zip");
            if (!isExe && !isMsi && !isZip) continue;

            bool installerName = lower.Contains("setup") || lower.Contains("installer") || lower.Contains("install");
            if (isMsi || (isExe && installerName))
            {
                kind = isMsi ? UpdateAssetKind.InstallerMsi : UpdateAssetKind.InstallerExe;
                score += 100; // installers are preferred: they handle shortcuts, upgrades and relaunch
            }
            else if (isZip)
            {
                kind = UpdateAssetKind.PortableZip;
                score += 60;
            }
            else
            {
                kind = UpdateAssetKind.SingleExe;
                score += 40;
            }

            if (lower.Contains(arch)) score += 50;
            else
            {
                bool otherArch = arch != "arm64" && lower.Contains("arm64") ||
                                 arch != "x64" && (lower.Contains("x64") || lower.Contains("amd64"));
                if (otherArch) score -= 100;
            }
            if (lower.Contains("win")) score += 10;
            if (lower.Contains("clouddock")) score += 10;
            if (kind == UpdateAssetKind.PortableZip && lower.Contains("portable")) score += 15;

            if (score > bestScore)
            {
                bestScore = score;
                best = asset with { Kind = kind };
            }
        }

        return best is not null && bestScore > 0 ? best : null;
    }

    // ───────────────────────── Download & apply ─────────────────────────

    /// <summary>
    /// Downloads the selected release asset, prepares it for installation and starts a detached helper
    /// that waits for this process to exit, applies the update and relaunches CloudDock.
    /// The caller must exit the application (AppController.ExitApplication) right after this returns success.
    /// </summary>
    public static async Task<UpdateDownloadResult> DownloadAndPrepareAsync(UpdateInfo info, IProgress<double>? progress, CancellationToken ct = default)
    {
        if (!info.CanAutoInstall)
            return new UpdateDownloadResult(false, false, "该 Release 没有适用于当前系统的自动更新包，请打开发布页手动下载。");
        if (!OperatingSystem.IsWindows())
            return new UpdateDownloadResult(false, false, "当前系统暂不支持自动安装更新，请打开发布页手动下载。");

        string exePath = Environment.ProcessPath ?? string.Empty;
        if (string.IsNullOrEmpty(exePath))
            return new UpdateDownloadResult(false, false, "无法确定当前程序路径。");

        try
        {
            string stagingDir = Path.Combine(Path.GetTempPath(), "CloudDockUpdate", SanitizePathSegment(info.LatestVersion));
            if (Directory.Exists(stagingDir)) Directory.Delete(stagingDir, recursive: true);
            Directory.CreateDirectory(stagingDir);

            string fileName = SanitizeFileName(string.IsNullOrWhiteSpace(info.AssetName) ? "update.bin" : info.AssetName);
            string downloadedFile = Path.Combine(stagingDir, fileName);

            progress?.Report(0);
            using (var response = await SharedHttp.Value.GetAsync(info.AssetUrl, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false))
            {
                if (!response.IsSuccessStatusCode)
                    return new UpdateDownloadResult(false, false, $"下载更新失败：GitHub 返回 HTTP {(int)response.StatusCode}。");
                long total = response.Content.Headers.ContentLength ?? info.AssetSize;
                await using var source = await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
                await using var target = new FileStream(downloadedFile, FileMode.Create, FileAccess.Write, FileShare.None, 16384, useAsync: true);
                byte[] buffer = new byte[16384];
                long received = 0;
                int read;
                int lastPercent = -1;
                while ((read = await source.ReadAsync(buffer, ct).ConfigureAwait(false)) > 0)
                {
                    await target.WriteAsync(buffer.AsMemory(0, read), ct).ConfigureAwait(false);
                    received += read;
                    if (total > 0 && progress is not null)
                    {
                        int percent = (int)Math.Clamp((double)received / total * 90.0, 0, 90);
                        if (percent != lastPercent)
                        {
                            lastPercent = percent;
                            progress.Report(percent);
                        }
                    }
                }
                await target.FlushAsync(ct).ConfigureAwait(false);
                if (received == 0)
                    return new UpdateDownloadResult(false, false, "下载的更新包为空，已取消更新。");
            }

            string applyCommand;
            string appDir = Path.GetDirectoryName(exePath) ?? string.Empty;

            switch (info.AssetKind)
            {
                case UpdateAssetKind.InstallerMsi:
                    applyCommand = "start \"\" /wait msiexec /i " + Quote(downloadedFile) + " /qn /norestart";
                    break;
                case UpdateAssetKind.InstallerExe:
                    // Inno Setup silent flags (used by the project's Windows setup packaging).
                    applyCommand = "start \"\" /wait " + Quote(downloadedFile) +
                                   " /VERYSILENT /SUPPRESSMSGBOXES /NORESTART /CLOSEAPPLICATIONS /RESTARTAPPLICATIONS";
                    break;
                case UpdateAssetKind.PortableZip:
                    string extractDir = Path.Combine(stagingDir, "extract");
                    ZipFile.ExtractToDirectory(downloadedFile, extractDir, overwriteFiles: true);
                    string? sourceDir = FindDirectoryContaining(extractDir, "CloudDock.exe");
                    if (sourceDir is null)
                        return new UpdateDownloadResult(false, false, "更新包中没有找到 CloudDock.exe，已取消自动更新。");
                    applyCommand = "robocopy " + Quote(sourceDir) + " " + Quote(appDir) +
                                   " /E /IS /IT /R:10 /W:1 /XF config.json clouddock.log /XD Cache >nul";
                    break;
                case UpdateAssetKind.SingleExe:
                    applyCommand = "copy /Y " + Quote(downloadedFile) + " " + Quote(exePath) + " >nul";
                    break;
                default:
                    return new UpdateDownloadResult(false, false, "未知的更新包类型。");
            }

            string scriptPath = Path.Combine(stagingDir, "apply-update.cmd");
            string script = BuildHelperScript(Environment.ProcessId, applyCommand, exePath);
            File.WriteAllText(scriptPath, script, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));

            var psi = new ProcessStartInfo
            {
                FileName = "cmd.exe",
                UseShellExecute = false,
                CreateNoWindow = true,
                WorkingDirectory = stagingDir,
            };
            psi.ArgumentList.Add("/c");
            psi.ArgumentList.Add(scriptPath);
            var helper = Process.Start(psi);
            if (helper is null)
                return new UpdateDownloadResult(false, false, "无法启动更新辅助进程。");

            progress?.Report(100);
            return new UpdateDownloadResult(true, true, "更新包已下载完成，CloudDock 将退出并自动安装更新，完成后会自动重新启动。");
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            return new UpdateDownloadResult(false, false, "下载或准备更新失败：" + ex.Message);
        }
    }

    private static string BuildHelperScript(int pid, string applyCommand, string exePath)
    {
        // Wait until this CloudDock process exits (up to ~40s), apply the update, then relaunch.
        var sb = new StringBuilder();
        sb.AppendLine("@echo off");
        sb.AppendLine("chcp 65001 >nul");
        sb.AppendLine("setlocal EnableDelayedExpansion");
        sb.AppendLine("set \"CDPID=" + pid + "\"");
        sb.AppendLine("ping -n 2 127.0.0.1 >nul");
        sb.AppendLine("set /a tries=0");
        sb.AppendLine(":wait");
        sb.AppendLine("tasklist /NH /FI \"PID eq !CDPID!\" 2>nul | find \"!CDPID!\" >nul");
        sb.AppendLine("if not errorlevel 1 (");
        sb.AppendLine("  set /a tries+=1");
        sb.AppendLine("  if !tries! LSS 20 (");
        sb.AppendLine("    ping -n 2 127.0.0.1 >nul");
        sb.AppendLine("    goto wait");
        sb.AppendLine("  )");
        sb.AppendLine(")");
        sb.AppendLine(applyCommand);
        sb.AppendLine("if exist " + Quote(exePath) + " start \"\" " + Quote(exePath));
        sb.AppendLine("del /f /q \"%~f0\" >nul 2>nul");
        return sb.ToString();
    }

    private static string? FindDirectoryContaining(string root, string fileName)
    {
        try
        {
            if (File.Exists(Path.Combine(root, fileName))) return root;
            foreach (string dir in Directory.EnumerateDirectories(root, "*", SearchOption.AllDirectories)
                         .OrderBy(d => d.Length))
            {
                if (File.Exists(Path.Combine(dir, fileName))) return dir;
            }
        }
        catch
        {
            // ignore enumeration errors
        }
        return null;
    }

    private static string Quote(string value) => "\"" + value.Replace("\"", string.Empty) + "\"";

    private static string SanitizePathSegment(string value)
    {
        var sb = new StringBuilder();
        foreach (char c in value)
            sb.Append(char.IsLetterOrDigit(c) || c == '.' || c == '-' || c == '_' ? c : '_');
        string result = sb.ToString().Trim('.');
        return result.Length == 0 ? "latest" : result;
    }

    private static string SanitizeFileName(string value)
    {
        string name = Path.GetFileName(value);
        foreach (char c in Path.GetInvalidFileNameChars())
            name = name.Replace(c, '_');
        return string.IsNullOrWhiteSpace(name) ? "update.bin" : name;
    }
}
