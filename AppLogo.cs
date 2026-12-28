using System;
using System.IO;
using System.Reflection;
using AwAUI;
using AwAUI.Graphics;
using AwAUI.Imaging;
using CloudDock.Core;

namespace CloudDock;

/// <summary>
/// Loads the application artwork from the embedded multi-resolution Assets/app.ico (provided Windows icon)
/// for the window/tray icons, and Assets/logo.png (the 256 px frame of the same icon) for the UI brand image.
/// The PNG is also materialised under app data so the markup &lt;img&gt; element can load it from disk.
/// </summary>
public static class AppLogo
{
    private const string ResourceName = "CloudDock.Assets.logo.png";
    private const string IconResourceName = "CloudDock.Assets.app.ico";
    private static readonly object Gate = new();
    private static byte[]? _png;
    private static byte[]? _ico;
    private static string? _logoFilePath;

    /// <summary>Raw bytes of the provided multi-resolution ICO (16/24/32/48/64/128/256 px).</summary>
    public static byte[] IconBytes
    {
        get
        {
            if (_ico is not null) return _ico;
            lock (Gate)
            {
                if (_ico is not null) return _ico;
                using var stream = typeof(AppLogo).Assembly.GetManifestResourceStream(IconResourceName);
                if (stream is not null)
                {
                    using var ms = new MemoryStream();
                    stream.CopyTo(ms);
                    _ico = ms.ToArray();
                }
                else
                {
                    string loose = Path.Combine(AppContext.BaseDirectory, "Assets", "app.ico");
                    _ico = File.Exists(loose) ? File.ReadAllBytes(loose) : [];
                }
                return _ico;
            }
        }
    }

    public static byte[] PngBytes
    {
        get
        {
            if (_png is not null) return _png;
            lock (Gate)
            {
                if (_png is not null) return _png;
                using var stream = typeof(AppLogo).Assembly.GetManifestResourceStream(ResourceName);
                if (stream is not null)
                {
                    using var ms = new MemoryStream();
                    stream.CopyTo(ms);
                    _png = ms.ToArray();
                }
                else
                {
                    // Fallback when the embedded resource is missing (for example a loose development build).
                    string loose = Path.Combine(AppContext.BaseDirectory, "Assets", "logo.png");
                    _png = File.Exists(loose) ? File.ReadAllBytes(loose) : [];
                }
                return _png;
            }
        }
    }

    /// <summary>Absolute path of a logo PNG on disk that the &lt;img&gt; element can load.</summary>
    public static string LogoFilePath
    {
        get
        {
            if (_logoFilePath is not null) return _logoFilePath;
            lock (Gate)
            {
                if (_logoFilePath is not null) return _logoFilePath;
                byte[] bytes = PngBytes;
                if (bytes.Length == 0)
                {
                    _logoFilePath = string.Empty;
                    return _logoFilePath;
                }
                try
                {
                    string dir = Path.Combine(AppPaths.AppDataDirectory, "Assets");
                    Directory.CreateDirectory(dir);
                    string path = Path.Combine(dir, "logo.png");
                    if (!File.Exists(path) || new FileInfo(path).Length != bytes.Length)
                        File.WriteAllBytes(path, bytes);
                    _logoFilePath = path;
                }
                catch (Exception ex)
                {
                    Log.Write("Extract logo failed: " + ex.Message);
                    string loose = Path.Combine(AppContext.BaseDirectory, "Assets", "logo.png");
                    _logoFilePath = File.Exists(loose) ? loose : string.Empty;
                }
                return _logoFilePath;
            }
        }
    }

    /// <summary>Window / taskbar icon: the 256 px frame from the provided ICO.</summary>
    public static Bitmap CreateWindowIcon()
    {
        try
        {
            if (IconBytes.Length > 0)
                return IcoCodec.Decode(IconBytes, 256);
        }
        catch (Exception ex)
        {
            Log.Write("Decode app.ico for window icon failed, falling back to PNG: " + ex.Message);
        }
        using var source = Decode();
        return Resize(source, 256);
    }

    /// <summary>System tray icon: the 64 px frame from the provided ICO (smoothly scaled by the shell for the tray).</summary>
    public static Bitmap CreateTrayIcon()
    {
        try
        {
            if (IconBytes.Length > 0)
                return IcoCodec.Decode(IconBytes, 64);
        }
        catch (Exception ex)
        {
            Log.Write("Decode app.ico for tray icon failed, falling back to PNG: " + ex.Message);
        }
        using var source = Decode();
        return Resize(source, 64);
    }

    private static Bitmap Decode() => ImageDecoder.Decode(PngBytes);

    /// <summary>High-quality box-filter downscale with alpha premultiplication (AOT-safe, no OS imaging dependency).</summary>
    private static Bitmap Resize(Bitmap source, int targetSize)
    {
        int sw = source.Width, sh = source.Height;
        byte[] src = source.ToRgbaUnpremultiplied();
        var dst = new byte[targetSize * targetSize * 4];
        for (int ty = 0; ty < targetSize; ty++)
        {
            int sy0 = ty * sh / targetSize;
            int sy1 = Math.Max(sy0 + 1, (ty + 1) * sh / targetSize);
            for (int tx = 0; tx < targetSize; tx++)
            {
                int sx0 = tx * sw / targetSize;
                int sx1 = Math.Max(sx0 + 1, (tx + 1) * sw / targetSize);
                double r = 0, g = 0, b = 0, a = 0;
                int count = 0;
                for (int y = sy0; y < sy1; y++)
                {
                    int row = y * sw * 4;
                    for (int x = sx0; x < sx1; x++)
                    {
                        int i = row + x * 4;
                        double alpha = src[i + 3] / 255.0;
                        r += src[i] * alpha;
                        g += src[i + 1] * alpha;
                        b += src[i + 2] * alpha;
                        a += src[i + 3];
                        count++;
                    }
                }
                int o = (ty * targetSize + tx) * 4;
                if (count == 0 || a <= 0)
                {
                    dst[o] = dst[o + 1] = dst[o + 2] = dst[o + 3] = 0;
                    continue;
                }
                double avgA = a / count;
                double scale = 255.0 / a; // divide premultiplied sums by total alpha
                dst[o] = ClampByte(r * scale);
                dst[o + 1] = ClampByte(g * scale);
                dst[o + 2] = ClampByte(b * scale);
                dst[o + 3] = ClampByte(avgA);
            }
        }
        return Bitmap.FromRgbaUnpremultiplied(dst, new PixelSize(targetSize, targetSize), PixelFormat.Rgba8888);
    }

    private static byte ClampByte(double value) =>
        value <= 0 ? (byte)0 : value >= 255 ? (byte)255 : (byte)Math.Round(value);
}
