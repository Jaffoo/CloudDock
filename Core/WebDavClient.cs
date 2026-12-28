using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Xml;
using System.Xml.Linq;

namespace CloudDock.Core;

public sealed record WebDavEntry(
    string Name,
    string RemotePath,
    bool IsDirectory,
    long Size,
    DateTimeOffset Created,
    DateTimeOffset Modified,
    string? ETag);

public sealed record WebDavQuota(
    bool Detected,
    bool UsedKnown,
    ulong TotalBytes,
    ulong UsedBytes,
    ulong AvailableBytes);

public sealed class WebDavException : Exception
{
    public int StatusCode { get; }
    public string Operation { get; }

    public WebDavException(int statusCode, string operation, string? message = null)
        : base(message ?? DescribeStatus(statusCode))
    {
        StatusCode = statusCode;
        Operation = operation;
    }

    public static string DescribeStatus(int code) => code switch
    {
        400 => "WebDAV 请求无效 (400)",
        401 => "认证失败 (401)，请检查用户名和密码",
        403 => "没有访问权限 (403)",
        404 => "远程路径不存在 (404)",
        405 => "WebDAV 服务器不支持该操作 (405)",
        409 => "远程父目录不存在或发生冲突 (409)",
        412 => "目标已存在或前置条件失败 (412)",
        423 => "远程资源被锁定 (423)",
        507 => "WebDAV 服务器空间不足 (507)",
        _ => $"WebDAV 服务器返回错误 ({code})",
    };
}

/// <summary>
/// Minimal, dependency-free WebDAV client (RFC 4918) with Basic auth, manual redirects and
/// RFC 4331 quota discovery. Thread-safe: all state is immutable after construction.
/// </summary>
public sealed class WebDavClient : IDisposable
{
    private const string PropFindAllBody =
        "<?xml version=\"1.0\" encoding=\"utf-8\"?>" +
        "<d:propfind xmlns:d=\"DAV:\"><d:prop>" +
        "<d:resourcetype/><d:getcontentlength/><d:getlastmodified/><d:creationdate/><d:getetag/><d:displayname/>" +
        "</d:prop></d:propfind>";

    private const string PropFindQuotaBody =
        "<?xml version=\"1.0\" encoding=\"utf-8\"?>" +
        "<d:propfind xmlns:d=\"DAV:\"><d:prop>" +
        "<d:resourcetype/><d:quota-used-bytes/><d:quota-available-bytes/>" +
        "</d:prop></d:propfind>";

    private readonly Uri _baseUri;
    private readonly string _baseText;
    private readonly HttpClient _http;
    private readonly string? _authorization;

    public Uri BaseUri => _baseUri;

    public WebDavClient(string url, string? username, string? password)
    {
        if (!Uri.TryCreate((url ?? string.Empty).Trim(), UriKind.Absolute, out var parsed) ||
            (parsed.Scheme != Uri.UriSchemeHttp && parsed.Scheme != Uri.UriSchemeHttps))
            throw new ArgumentException("WebDAV 地址必须是有效的 http:// 或 https:// URL。", nameof(url));

        string text = parsed.GetLeftPart(UriPartial.Path).TrimEnd('/') + "/";
        _baseUri = new Uri(text);
        _baseText = text;

        if (!string.IsNullOrEmpty(username))
        {
            string token = Convert.ToBase64String(Encoding.UTF8.GetBytes(username + ":" + (password ?? string.Empty)));
            _authorization = "Basic " + token;
        }

        var handler = new SocketsHttpHandler
        {
            AllowAutoRedirect = false,
            UseCookies = false,
            AutomaticDecompression = DecompressionMethods.GZip | DecompressionMethods.Deflate,
            ConnectTimeout = TimeSpan.FromSeconds(15),
            PooledConnectionLifetime = TimeSpan.FromMinutes(5),
        };
        _http = new HttpClient(handler) { Timeout = TimeSpan.FromMinutes(30) };
    }

    // ───────────────────────── Path helpers ─────────────────────────

    /// <summary>Normalizes a WinFsp-style remote path: "\", "\dir", "\dir\file.txt".</summary>
    public static string NormalizeRemotePath(string? path)
    {
        if (string.IsNullOrEmpty(path)) return "\\";
        var parts = path.Replace('/', '\\').Split('\\', StringSplitOptions.RemoveEmptyEntries);
        return parts.Length == 0 ? "\\" : "\\" + string.Join("\\", parts);
    }

    public static string GetName(string remotePath)
    {
        string p = NormalizeRemotePath(remotePath);
        int i = p.LastIndexOf('\\');
        return i <= 0 ? string.Empty : p[(i + 1)..];
    }

    public static string GetParent(string remotePath)
    {
        string p = NormalizeRemotePath(remotePath);
        int i = p.LastIndexOf('\\');
        return i <= 0 ? "\\" : p[..i];
    }

    public static string Combine(string parent, string name)
    {
        string p = NormalizeRemotePath(parent);
        return p == "\\" ? "\\" + name : p + "\\" + name;
    }

    public Uri BuildUri(string remotePath, bool trailingSlash = false)
    {
        string rel = NormalizeRemotePath(remotePath).Trim('\\');
        string encoded = rel.Length == 0
            ? string.Empty
            : string.Join("/", rel.Split('\\').Select(Uri.EscapeDataString));
        string url = _baseText + encoded;
        if (trailingSlash && !url.EndsWith('/')) url += "/";
        return new Uri(url);
    }

    private string RemoteFromHref(string href)
    {
        string absolutePath;
        if (Uri.TryCreate(href, UriKind.Absolute, out var abs))
        {
            absolutePath = abs.AbsolutePath;
        }
        else if (Uri.TryCreate(new Uri(_baseUri.GetLeftPart(UriPartial.Authority)), href, out var rel))
        {
            absolutePath = rel.AbsolutePath;
        }
        else
        {
            absolutePath = href.Split('?', '#')[0];
        }

        string decoded = Uri.UnescapeDataString(absolutePath);
        string basePath = Uri.UnescapeDataString(_baseUri.AbsolutePath);
        if (!basePath.EndsWith('/')) basePath += "/";

        if (decoded.StartsWith(basePath, StringComparison.Ordinal))
        {
            string rel = decoded[basePath.Length..].Trim('/');
            return rel.Length == 0 ? "\\" : "\\" + rel.Replace('/', '\\');
        }
        if (string.Equals(decoded.TrimEnd('/'), basePath.TrimEnd('/'), StringComparison.Ordinal))
            return "\\";
        return string.Empty; // outside of base — caller falls back to the href's last segment
    }

    // ───────────────────────── Core send ─────────────────────────

    private async Task<HttpResponseMessage> SendAsync(
        HttpMethod method,
        Uri uri,
        Func<HttpContent?>? contentFactory,
        Action<HttpRequestMessage>? configure,
        CancellationToken ct)
    {
        Uri current = uri;
        for (int attempt = 0; attempt < 5; attempt++)
        {
            using var request = new HttpRequestMessage(method, current);
            if (contentFactory is not null)
            {
                var content = contentFactory();
                if (content is not null) request.Content = content;
            }
            if (_authorization is not null)
                request.Headers.TryAddWithoutValidation("Authorization", _authorization);
            request.Headers.TryAddWithoutValidation("User-Agent", "CloudDock/1.0");
            configure?.Invoke(request);

            var response = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);

            if ((int)response.StatusCode is 301 or 302 or 307 or 308 &&
                response.Headers.Location is { } location)
            {
                Uri next = location.IsAbsoluteUri ? location : new Uri(current, location);
                response.Dispose();
                current = next;
                continue;
            }
            return response;
        }
        throw new WebDavException(310, "redirect", "WebDAV 重定向次数过多");
    }

    private static HttpContent XmlContent(string xml)
    {
        var content = new StringContent(xml, Encoding.UTF8);
        content.Headers.ContentType = new MediaTypeHeaderValue("application/xml") { CharSet = "utf-8" };
        return content;
    }

    private static async Task ThrowForStatusAsync(HttpResponseMessage response, string operation, CancellationToken ct)
    {
        int code = (int)response.StatusCode;
        string detail = string.Empty;
        try
        {
            string body = await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
            if (!string.IsNullOrWhiteSpace(body))
            {
                // Never surface huge HTML error pages; a short snippet helps diagnose proxy/server errors.
                string compact = body.Replace('\r', ' ').Replace('\n', ' ').Trim();
                if (compact.Length > 180) compact = compact[..180] + "…";
                detail = compact;
            }
        }
        catch
        {
            // ignore body read failure
        }
        string msg = WebDavException.DescribeStatus(code);
        if (detail.Length > 0 && code != 401 && code != 403)
            msg += " — " + detail;
        throw new WebDavException(code, operation, msg);
    }

    private static async Task<XDocument> ReadXmlAsync(HttpResponseMessage response, string operation, CancellationToken ct)
    {
        try
        {
            await using var stream = await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
            return await XDocument.LoadAsync(stream, LoadOptions.None, ct).ConfigureAwait(false);
        }
        catch (XmlException ex)
        {
            throw new WebDavException((int)response.StatusCode, operation, "服务器返回了无法解析的 WebDAV 响应：" + ex.Message);
        }
    }

    // ───────────────────────── WebDAV operations ─────────────────────────

    /// <summary>
    /// Verifies connectivity/credentials and reads RFC 4331 quota. Servers that do not expose quota
    /// return Detected=false (the caller then falls back to 1 TB).
    /// </summary>
    public async Task<WebDavQuota> ProbeAndGetQuotaAsync(CancellationToken ct = default)
    {
        using var response = await SendAsync(
            new HttpMethod("PROPFIND"),
            BuildUri("\\", trailingSlash: true),
            () => XmlContent(PropFindQuotaBody),
            req => req.Headers.TryAddWithoutValidation("Depth", "0"),
            ct).ConfigureAwait(false);

        if ((int)response.StatusCode == 405 || (int)response.StatusCode == 501)
            return new WebDavQuota(false, false, 0, 0, 0);
        if ((int)response.StatusCode != 207)
            await ThrowForStatusAsync(response, "quota", ct).ConfigureAwait(false);

        var doc = await ReadXmlAsync(response, "quota", ct).ConfigureAwait(false);
        var props = FirstPropElement(doc);
        if (props is null)
            return new WebDavQuota(false, false, 0, 0, 0);

        ulong? used = ParseNullableUInt64(GetPropValue(props, "quota-used-bytes"));
        ulong? available = ParseNullableUInt64(GetPropValue(props, "quota-available-bytes"));

        if (used is { } u && available is { } a)
        {
            ulong total = u > ulong.MaxValue - a ? ulong.MaxValue : u + a;
            bool detected = total > 0 && a != ulong.MaxValue;
            if (detected)
                return new WebDavQuota(true, true, total, Math.Min(u, total), Math.Min(a, total));
        }
        if (used is { } u2)
            return new WebDavQuota(false, true, 0, u2, available ?? 0);
        if (available is { } a2 && a2 != ulong.MaxValue)
            return new WebDavQuota(false, false, 0, 0, a2);
        return new WebDavQuota(false, false, 0, 0, 0);
    }

    public async Task<WebDavEntry?> StatAsync(string remotePath, CancellationToken ct = default)
    {
        string path = NormalizeRemotePath(remotePath);
        using var response = await SendAsync(
            new HttpMethod("PROPFIND"),
            BuildUri(path, trailingSlash: false),
            () => XmlContent(PropFindAllBody),
            req => req.Headers.TryAddWithoutValidation("Depth", "0"),
            ct).ConfigureAwait(false);

        int code = (int)response.StatusCode;
        if (code == 404 || code == 410) return null;
        if (code != 207)
            await ThrowForStatusAsync(response, "stat", ct).ConfigureAwait(false);

        var doc = await ReadXmlAsync(response, "stat", ct).ConfigureAwait(false);
        foreach (var entry in ParseEntries(doc, path, path))
            return entry;
        return null;
    }

    public async Task<List<WebDavEntry>> ListAsync(string remoteDirectory, CancellationToken ct = default)
    {
        string dir = NormalizeRemotePath(remoteDirectory);
        using var response = await SendAsync(
            new HttpMethod("PROPFIND"),
            BuildUri(dir, trailingSlash: true),
            () => XmlContent(PropFindAllBody),
            req => req.Headers.TryAddWithoutValidation("Depth", "1"),
            ct).ConfigureAwait(false);

        int code = (int)response.StatusCode;
        if (code == 404 || code == 410)
            throw new WebDavException(404, "list");
        if (code != 207)
            await ThrowForStatusAsync(response, "list", ct).ConfigureAwait(false);

        var doc = await ReadXmlAsync(response, "list", ct).ConfigureAwait(false);
        var result = new List<WebDavEntry>();
        foreach (var entry in ParseEntries(doc, dir, dir))
        {
            if (string.Equals(entry.RemotePath, dir, StringComparison.OrdinalIgnoreCase))
                continue; // the directory itself
            // Depth:1 should only return direct children; never trust a server that returns grandchildren.
            if (!string.Equals(GetParent(entry.RemotePath), dir, StringComparison.OrdinalIgnoreCase))
                continue;
            result.Add(entry);
        }
        return result;
    }

    public async Task DownloadToFileAsync(string remotePath, string localTempFile, CancellationToken ct = default)
    {
        string path = NormalizeRemotePath(remotePath);
        using var response = await SendAsync(
            HttpMethod.Get,
            BuildUri(path, trailingSlash: false),
            null,
            req => req.Headers.TryAddWithoutValidation("Accept-Encoding", "identity"),
            ct).ConfigureAwait(false);

        if (!response.IsSuccessStatusCode)
            await ThrowForStatusAsync(response, "download", ct).ConfigureAwait(false);

        string? dir = Path.GetDirectoryName(localTempFile);
        if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);

        await using (var source = await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false))
        await using (var target = new FileStream(localTempFile, FileMode.Create, FileAccess.Write, FileShare.None, 81920, useAsync: true))
        {
            await source.CopyToAsync(target, 81920, ct).ConfigureAwait(false);
            await target.FlushAsync(ct).ConfigureAwait(false);
        }
    }

    public async Task UploadFileAsync(string remotePath, string localFile, CancellationToken ct = default)
    {
        string path = NormalizeRemotePath(remotePath);
        Uri uri = BuildUri(path, trailingSlash: false);
        using var response = await SendAsync(
            HttpMethod.Put,
            uri,
            () =>
            {
                var fs = new FileStream(localFile, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 81920, useAsync: true);
                var sc = new StreamContent(fs, 81920);
                sc.Headers.ContentType = new MediaTypeHeaderValue("application/octet-stream");
                return sc;
            },
            null,
            ct).ConfigureAwait(false);

        if (!response.IsSuccessStatusCode)
            await ThrowForStatusAsync(response, "upload", ct).ConfigureAwait(false);
    }

    public async Task MkcolAsync(string remoteDirectory, CancellationToken ct = default)
    {
        string path = NormalizeRemotePath(remoteDirectory);
        using var response = await SendAsync(
            new HttpMethod("MKCOL"),
            BuildUri(path, trailingSlash: true),
            null, null, ct).ConfigureAwait(false);

        if (!response.IsSuccessStatusCode)
            await ThrowForStatusAsync(response, "mkcol", ct).ConfigureAwait(false);
    }

    public async Task DeleteAsync(string remotePath, CancellationToken ct = default)
    {
        string path = NormalizeRemotePath(remotePath);
        using var response = await SendAsync(
            HttpMethod.Delete,
            BuildUri(path, trailingSlash: false),
            null, null, ct).ConfigureAwait(false);

        int code = (int)response.StatusCode;
        if (code == 207)
        {
            // Multi-status delete: accept when every inner status is 2xx.
            var doc = await ReadXmlAsync(response, "delete", ct).ConfigureAwait(false);
            bool anyError = false;
            foreach (var statusEl in doc.Descendants().Where(x => x.Name.LocalName == "status"))
            {
                int inner = ExtractStatusCode(statusEl.Value);
                if (inner == 0 || inner >= 400) { anyError = true; break; }
            }
            if (anyError) throw new WebDavException(500, "delete", "删除远程资源时部分项目失败");
            return;
        }
        if (!response.IsSuccessStatusCode)
            await ThrowForStatusAsync(response, "delete", ct).ConfigureAwait(false);
    }

    public async Task MoveAsync(string sourceRemotePath, string destinationRemotePath, bool overwrite, CancellationToken ct = default)
    {
        string source = NormalizeRemotePath(sourceRemotePath);
        string destination = NormalizeRemotePath(destinationRemotePath);
        Uri destinationUri = BuildUri(destination, trailingSlash: false);
        using var response = await SendAsync(
            new HttpMethod("MOVE"),
            BuildUri(source, trailingSlash: false),
            null,
            req =>
            {
                req.Headers.TryAddWithoutValidation("Destination", destinationUri.AbsoluteUri);
                req.Headers.TryAddWithoutValidation("Overwrite", overwrite ? "T" : "F");
            },
            ct).ConfigureAwait(false);

        if (!response.IsSuccessStatusCode)
            await ThrowForStatusAsync(response, "move", ct).ConfigureAwait(false);
    }

    // ───────────────────────── XML parsing ─────────────────────────

    private IEnumerable<WebDavEntry> ParseEntries(XDocument doc, string requestedPath, string fallbackRemote)
    {
        XNamespace dav = "DAV:";
        foreach (var response in doc.Descendants().Where(e => e.Name.LocalName == "response"))
        {
            string href = response.Elements().FirstOrDefault(e => e.Name.LocalName == "href")?.Value.Trim() ?? string.Empty;

            XElement? props = null;
            foreach (var propstat in response.Elements().Where(e => e.Name.LocalName == "propstat"))
            {
                string statusText = propstat.Elements().FirstOrDefault(e => e.Name.LocalName == "status")?.Value ?? string.Empty;
                bool ok = statusText.Length == 0 || ExtractStatusCode(statusText) is >= 200 and < 300;
                var prop = propstat.Elements().FirstOrDefault(e => e.Name.LocalName == "prop");
                if (prop is null) continue;
                if (ok) { props = prop; break; }
                props ??= prop;
            }
            props ??= response.Elements().FirstOrDefault(e => e.Name.LocalName == "prop");
            if (props is null) continue;

            string resolved = string.IsNullOrEmpty(href) ? string.Empty : RemoteFromHref(href);
            string remote = resolved.Length > 0 ? resolved : NormalizeRemotePath(fallbackRemote);
            string lastSegment = LastHrefSegment(href);
            string name = GetName(remote);
            if (name.Length == 0) name = lastSegment;
            if (resolved.Length == 0 && lastSegment.Length > 0 && fallbackRemote == "\\")
                remote = "\\" + lastSegment;

            bool isDir = props.Elements().Any(e => e.Name.LocalName == "resourcetype" &&
                                                   e.Elements().Any(c => c.Name.LocalName == "collection"));

            long size = 0;
            if (!isDir)
            {
                string? lengthText = GetPropValue(props, "getcontentlength");
                if (long.TryParse(lengthText, NumberStyles.Integer, CultureInfo.InvariantCulture, out long parsed) && parsed >= 0)
                    size = parsed;
            }

            DateTimeOffset created = ParseDate(GetPropValue(props, "creationdate"));
            DateTimeOffset modified = ParseDate(GetPropValue(props, "getlastmodified"));
            if (created == DateTimeOffset.MinValue) created = modified;
            if (modified == DateTimeOffset.MinValue) modified = created;
            string? etag = GetPropValue(props, "getetag");

            yield return new WebDavEntry(name, remote, isDir, size,
                created == DateTimeOffset.MinValue ? DateTimeOffset.UtcNow : created,
                modified == DateTimeOffset.MinValue ? DateTimeOffset.UtcNow : modified,
                etag);
        }
    }

    private static XElement? FirstPropElement(XDocument doc)
    {
        foreach (var response in doc.Descendants().Where(e => e.Name.LocalName == "response"))
        {
            foreach (var propstat in response.Elements().Where(e => e.Name.LocalName == "propstat"))
            {
                string statusText = propstat.Elements().FirstOrDefault(e => e.Name.LocalName == "status")?.Value ?? string.Empty;
                bool ok = statusText.Length == 0 || ExtractStatusCode(statusText) is >= 200 and < 300;
                var prop = propstat.Elements().FirstOrDefault(e => e.Name.LocalName == "prop");
                if (prop is not null && ok) return prop;
            }
            var fallback = response.Elements().FirstOrDefault(e => e.Name.LocalName == "prop");
            if (fallback is not null) return fallback;
        }
        return null;
    }

    private static string? GetPropValue(XElement props, string localName) =>
        props.Elements().FirstOrDefault(e => e.Name.LocalName == localName)?.Value.Trim();

    private static ulong? ParseNullableUInt64(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return null;
        if (text.StartsWith('-')) return null; // -1 / negative means unknown/unlimited on some servers
        if (ulong.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out ulong value)) return value;
        return null;
    }

    private static string LastHrefSegment(string href)
    {
        if (string.IsNullOrEmpty(href)) return string.Empty;
        string path = href;
        int q = path.IndexOfAny(['?', '#']);
        if (q >= 0) path = path[..q];
        path = path.TrimEnd('/');
        int slash = path.LastIndexOf('/');
        string seg = slash >= 0 ? path[(slash + 1)..] : path;
        try { return Uri.UnescapeDataString(seg); }
        catch { return seg; }
    }

    private static DateTimeOffset ParseDate(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return DateTimeOffset.MinValue;
        string s = text.Trim();
        if (DateTimeOffset.TryParseExact(s, "r", CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var rfc))
            return rfc;
        if (DateTimeOffset.TryParse(s, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var dto))
            return dto;
        return DateTimeOffset.MinValue;
    }

    private static int ExtractStatusCode(string statusLine)
    {
        // "HTTP/1.1 200 OK"
        var parts = statusLine.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        foreach (var part in parts)
            if (int.TryParse(part, NumberStyles.Integer, CultureInfo.InvariantCulture, out int code))
                return code;
        return 0;
    }

    public void Dispose() => _http.Dispose();
}
