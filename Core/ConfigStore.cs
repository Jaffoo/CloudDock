using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace CloudDock.Core;

/// <summary>Application settings stored under config.json → "config".</summary>
public sealed record AppConfig
{
    /// <summary>Default cache size limit: 5 GiB.</summary>
    public const long DefaultCacheLimitBytes = 5L * 1024 * 1024 * 1024;

    /// <summary>Cache root. Empty = default (user/appdata/local/CloudDock/Cache).</summary>
    public string CachePath { get; set; } = string.Empty;

    /// <summary>
    /// Maximum total size of cached file content across all drives, in bytes. Defaults to 5 GiB.
    /// When exceeded, the least-recently-used cache files that are not in use are removed.
    /// </summary>
    public long CacheLimitBytes { get; set; } = DefaultCacheLimitBytes;

    /// <summary>Launch silently (no main window) when the user logs in.</summary>
    public bool AutoStart { get; set; }

    /// <summary>Enable the system tray icon.</summary>
    public bool TrayEnabled { get; set; } = true;
}

/// <summary>One WebDAV drive stored under config.json → "webdav".</summary>
public sealed record WebDavDriveConfig
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N");

    /// <summary>Unique display name; also used as the default cache folder name.</summary>
    public string Name { get; set; } = string.Empty;

    /// <summary>Drive letter A–Z (Windows drive letter; identifier / mount folder name on macOS & Linux).</summary>
    public string Letter { get; set; } = "Z";

    public string Url { get; set; } = string.Empty;

    public string Username { get; set; } = string.Empty;

    public string Password { get; set; } = string.Empty;

    /// <summary>Manual capacity in bytes. Null = auto: use the WebDAV quota, otherwise 1 TB.</summary>
    public long? SizeBytes { get; set; }

    /// <summary>
    /// Persisted mount state ("was mounted"). Set when the user mounts the drive and cleared on explicit
    /// unmount. When auto-start is enabled, Windows logon re-mounts every drive whose value is true.
    /// Restored at runtime only — saving the drive form never mounts or unmounts anything.
    /// </summary>
    public bool Mounted { get; set; }
}

/// <summary>Root JSON document: { "config": { }, "webdav": [ { } ] }.</summary>
public sealed class ConfigDocument
{
    public AppConfig Config { get; set; } = new();

    public List<WebDavDriveConfig> Webdav { get; set; } = [];
}

[JsonSourceGenerationOptions(
    WriteIndented = true,
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    ReadCommentHandling = JsonCommentHandling.Skip,
    AllowTrailingCommas = true)]
[JsonSerializable(typeof(ConfigDocument))]
internal sealed partial class CloudDockJsonContext : JsonSerializerContext
{
}

/// <summary>Loads/saves config.json atomically. All access is serialized through a lock.</summary>
public sealed class ConfigStore
{
    private readonly object _gate = new();
    public string FilePath { get; }

    public ConfigStore(string? filePath = null)
    {
        FilePath = filePath ?? AppPaths.ConfigFile;
    }

    public ConfigDocument LoadOrCreate()
    {
        lock (_gate)
        {
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(FilePath)!);
                if (File.Exists(FilePath))
                {
                    string json = File.ReadAllText(FilePath);
                    var doc = JsonSerializer.Deserialize(json, CloudDockJsonContext.Default.ConfigDocument);
                    if (doc is not null)
                    {
                        doc.Config ??= new AppConfig();
                        doc.Webdav ??= [];
                        Normalize(doc);
                        return doc;
                    }
                }
            }
            catch (Exception ex)
            {
                Log.Write("Config load failed: " + ex.Message);
                TryBackupCorrupt();
            }

            var fresh = new ConfigDocument();
            try { Save(fresh); }
            catch (Exception ex) { Log.Write("Config initial save failed: " + ex.Message); }
            return fresh;
        }
    }

    public void Save(ConfigDocument document)
    {
        lock (_gate)
        {
            Normalize(document);
            string? dir = Path.GetDirectoryName(FilePath);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
            string json = JsonSerializer.Serialize(document, CloudDockJsonContext.Default.ConfigDocument);
            string tmp = FilePath + ".tmp";
            File.WriteAllText(tmp, json);
            File.Move(tmp, FilePath, overwrite: true);
        }
    }

    private static void Normalize(ConfigDocument doc)
    {
        doc.Config.CachePath ??= string.Empty;
        doc.Config.CachePath = doc.Config.CachePath.Trim();
        if (doc.Config.CacheLimitBytes <= 0)
            doc.Config.CacheLimitBytes = AppConfig.DefaultCacheLimitBytes;
        foreach (var d in doc.Webdav)
        {
            d.Id = string.IsNullOrWhiteSpace(d.Id) ? Guid.NewGuid().ToString("N") : d.Id.Trim();
            d.Name = (d.Name ?? string.Empty).Trim();
            d.Letter = NormalizeLetter(d.Letter);
            d.Url = (d.Url ?? string.Empty).Trim();
            d.Username = (d.Username ?? string.Empty).Trim();
            d.Password ??= string.Empty;
            if (d.SizeBytes is <= 0) d.SizeBytes = null;
        }
    }

    public static string NormalizeLetter(string? letter)
    {
        if (string.IsNullOrWhiteSpace(letter)) return "Z";
        char c = char.ToUpperInvariant(letter.Trim().TrimEnd(':')[0]);
        return c is >= 'A' and <= 'Z' ? c.ToString() : "Z";
    }

    private void TryBackupCorrupt()
    {
        try
        {
            if (!File.Exists(FilePath)) return;
            string backup = FilePath + ".corrupt-" + DateTime.Now.ToString("yyyyMMddHHmmss");
            File.Copy(FilePath, backup, overwrite: true);
        }
        catch
        {
            // best effort
        }
    }
}
