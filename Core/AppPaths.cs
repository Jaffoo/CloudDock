using System;
using System.IO;
using System.Text;
using System.Threading;

namespace CloudDock.Core;

/// <summary>Well-known on-disk locations for CloudDock.</summary>
public static class AppPaths
{
    public const string AppName = "CloudDock";
    public const string AppVersion = "1.0.0";

    private static readonly Lazy<string> ResolvedDataDirectory =
        new(ResolveAppDataDirectory, LazyThreadSafetyMode.ExecutionAndPublication);

    private static bool s_softwareFallback;
    private static bool s_userProfileWriteFailed;

    /// <summary>
    /// Data directory (config.json, Cache, logs) resolved in this order:
    /// 1. CLOUDDOCK_DATA_DIR environment variable (explicit portable/test override);
    /// 2. %LOCALAPPDATA%\CloudDock (read from the LOCALAPPDATA environment variable);
    /// 3. %USERPROFILE%\AppData\Local\CloudDock (derived from the USERPROFILE environment variable);
    /// 4. the software directory (AppContext.BaseDirectory) when the user AppData path cannot be
    ///    resolved or is not writable.
    /// </summary>
    public static string AppDataDirectory => ResolvedDataDirectory.Value;

    /// <summary>True when data had to be stored beside CloudDock.exe because user AppData was unavailable/unwritable.</summary>
    public static bool UsesSoftwareDirectoryFallback
    {
        get { _ = AppDataDirectory; return s_softwareFallback; }
    }

    /// <summary>
    /// True when a user AppData folder was advertised by the environment but could not be written to
    /// and CloudDock fell back to its own directory. Restricted/sandboxed sessions like this usually
    /// also refuse to launch explorer.exe, so shell-based "open folder" actions are replaced with a
    /// clipboard fallback instead of triggering an OS error dialog.
    /// </summary>
    public static bool IsShellLaunchLikelyBlocked
    {
        get { _ = AppDataDirectory; return s_softwareFallback && s_userProfileWriteFailed; }
    }

    private static string ResolveAppDataDirectory()
    {
        string? overrideDir = ReadEnv("CLOUDDOCK_DATA_DIR");
        if (overrideDir is not null)
            return NormalizeDirectory(overrideDir) ?? overrideDir;

        // 1) %LOCALAPPDATA%\CloudDock
        string? candidate = BuildUserAppDataCandidate(ReadEnv("LOCALAPPDATA"));
        if (candidate is not null)
        {
            if (TryPrepareDirectory(candidate)) return candidate;
            s_userProfileWriteFailed = true;
        }

        // 2) %USERPROFILE%\AppData\Local\CloudDock
        string? userProfile = ReadEnv("USERPROFILE");
        if (userProfile is not null)
        {
            string? profileRoot = NormalizeDirectory(userProfile);
            if (profileRoot is not null)
            {
                candidate = BuildUserAppDataCandidate(Path.Combine(profileRoot, "AppData", "Local"));
                if (candidate is not null)
                {
                    if (TryPrepareDirectory(candidate)) return candidate;
                    s_userProfileWriteFailed = true;
                }
            }
        }

        // 3) Fallback: the directory that contains the application (CloudDock.exe).
        s_softwareFallback = true;
        string baseDir = AppContext.BaseDirectory;
        return NormalizeDirectory(string.IsNullOrWhiteSpace(baseDir) ? AppContext.BaseDirectory : baseDir) ?? baseDir;
    }

    private static string? ReadEnv(string name)
    {
        string? value = Environment.GetEnvironmentVariable(name);
        if (string.IsNullOrWhiteSpace(value)) return null;
        value = value.Trim().Trim('"').Trim();
        return value.Length == 0 ? null : value;
    }

    private static string? BuildUserAppDataCandidate(string? userAppDataRoot)
    {
        if (userAppDataRoot is null) return null;
        string? root = NormalizeDirectory(userAppDataRoot);
        if (root is null || !Path.IsPathRooted(root)) return null;
        return Path.Combine(root, AppName);
    }

    private static string? NormalizeDirectory(string path)
    {
        try
        {
            string full = Path.GetFullPath(path.Trim());
            if (full.Length > 3)
                full = full.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            return full;
        }
        catch
        {
            return null;
        }
    }

    private static bool TryPrepareDirectory(string directory)
    {
        try
        {
            Directory.CreateDirectory(directory);
            string probe = Path.Combine(directory, ".clouddock-write-test-" + Guid.NewGuid().ToString("N"));
            File.WriteAllText(probe, "ok");
            File.Delete(probe);
            return true;
        }
        catch
        {
            return false;
        }
    }

    public static string ConfigFile => Path.Combine(AppDataDirectory, "config.json");

    /// <summary>user/appdata/local/{AppName}/Cache</summary>
    public static string DefaultCacheRoot => Path.Combine(AppDataDirectory, "Cache");

    public static string LogFile => Path.Combine(AppDataDirectory, "clouddock.log");

    public static string MountsDirectory => Path.Combine(AppDataDirectory, "Mounts");

    public static void EnsureAppDataDirectory()
    {
        try { Directory.CreateDirectory(AppDataDirectory); }
        catch (Exception ex) { Log.Write("EnsureAppDataDirectory failed: " + ex.Message); }
    }

    /// <summary>Resolves the configured cache root; blank means the default.</summary>
    public static string ResolveCacheRoot(string? configured)
    {
        if (string.IsNullOrWhiteSpace(configured))
            return DefaultCacheRoot;
        try { return Path.GetFullPath(configured.Trim()); }
        catch { return configured.Trim(); }
    }

    /// <summary>Cache directory for one drive: {root}/{WebDavName}. Illegal file-name characters are sanitized.</summary>
    public static string DriveCacheDirectory(string cacheRoot, string driveName, string driveId)
    {
        string safe = SanitizeFolderName(driveName);
        if (string.IsNullOrWhiteSpace(safe))
            safe = "drive";
        if (!string.Equals(safe, driveName, StringComparison.Ordinal))
        {
            // Avoid collisions between names that only differ by characters illegal in a path.
            string suffix = string.IsNullOrEmpty(driveId) ? string.Empty : "-" + driveId[..Math.Min(6, driveId.Length)];
            safe += suffix;
        }
        return Path.Combine(cacheRoot, safe);
    }

    public static string SanitizeFolderName(string? name)
    {
        if (string.IsNullOrEmpty(name)) return string.Empty;
        var invalid = Path.GetInvalidFileNameChars();
        var sb = new StringBuilder(name.Length);
        foreach (char c in name.Trim())
        {
            bool bad = c < 32 || c == '/' || c == '\\' || c == ':' || c == '*' || c == '?' || c == '"' ||
                       c == '<' || c == '>' || c == '|' || Array.IndexOf(invalid, c) >= 0;
            sb.Append(bad ? '_' : c);
        }
        // Windows reserves trailing dots/spaces and device names.
        string result = sb.ToString().TrimEnd('.', ' ');
        if (result.Length == 0) result = "drive";
        string upper = result.ToUpperInvariant();
        string[] reserved = ["CON", "PRN", "AUX", "NUL", "COM1", "COM2", "COM3", "COM4", "COM5", "COM6", "COM7", "COM8", "COM9", "LPT1", "LPT2", "LPT3", "LPT4", "LPT5", "LPT6", "LPT7", "LPT8", "LPT9"];
        if (Array.IndexOf(reserved, upper) >= 0) result += "_";
        return result;
    }
}

/// <summary>Minimal thread-safe file logger (never throws into callers).</summary>
public static class Log
{
    private static readonly object Gate = new();

    public static void Write(string message)
    {
        try
        {
            lock (Gate)
            {
                Directory.CreateDirectory(AppPaths.AppDataDirectory);
                File.AppendAllText(AppPaths.LogFile,
                    $"[{DateTime.Now:yyyy-MM-dd HH:mm:ss}] {message}{Environment.NewLine}");
            }
        }
        catch
        {
            // Logging must never break file-system operations.
        }
    }
}
