using System.Collections.Concurrent;
using System.Runtime.InteropServices.WindowsRuntime;
using Windows.Graphics.Imaging;
using Windows.Storage.Streams;

namespace Greenroom;

/// <summary>
/// Loads bundled Segoe Fluent Icons PNGs and renders lightweight progress bar images
/// into base64 data URIs for Adaptive Card image elements.
/// </summary>
internal static class ImageHelper
{
    private static readonly ConcurrentDictionary<string, string> BundledIconCache =
        new(StringComparer.OrdinalIgnoreCase);

    private static readonly ConcurrentDictionary<string, string> RoundedArtCache =
        new(StringComparer.OrdinalIgnoreCase);

    private static readonly ConcurrentDictionary<string, string> TintedIconCache =
        new(StringComparer.OrdinalIgnoreCase);

    private static readonly HttpClient Http = new();

    public static (byte R, byte G, byte B) ParseHexRgb(string? hex)
    {
        if (!string.IsNullOrWhiteSpace(hex))
        {
            var clean = hex.Trim().TrimStart('#');
            if (clean.Length == 6 &&
                byte.TryParse(clean[0..2], System.Globalization.NumberStyles.HexNumber, null, out byte r) &&
                byte.TryParse(clean[2..4], System.Globalization.NumberStyles.HexNumber, null, out byte g) &&
                byte.TryParse(clean[4..6], System.Globalization.NumberStyles.HexNumber, null, out byte b))
            {
                return (r, g, b);
            }
        }

        return (0x1D, 0xB9, 0x54);
    }

    public static async Task<string> GetTintedIconDataUriAsync(string relativePath, string? accentHex)
    {
        if (string.IsNullOrWhiteSpace(accentHex) || string.Equals(accentHex, "#1DB954", StringComparison.OrdinalIgnoreCase))
        {
            return GetBundledIconDataUri(relativePath);
        }

        var key = $"{relativePath}|{accentHex}";
        if (TintedIconCache.TryGetValue(key, out var cached))
        {
            return cached;
        }

        var fullPath = Path.Combine(AppContext.BaseDirectory, relativePath);
        if (!File.Exists(fullPath))
        {
            return string.Empty;
        }

        try
        {
            var (tr, tg, tb) = ParseHexRgb(accentHex);
            var bytes = File.ReadAllBytes(fullPath);
            using var inStream = new InMemoryRandomAccessStream();
            await inStream.WriteAsync(bytes.AsBuffer());
            inStream.Seek(0);

            var decoder = await BitmapDecoder.CreateAsync(inStream);
            var pixelData = await decoder.GetPixelDataAsync(
                BitmapPixelFormat.Bgra8,
                BitmapAlphaMode.Premultiplied,
                new BitmapTransform(),
                ExifOrientationMode.IgnoreExifOrientation,
                ColorManagementMode.DoNotColorManage);

            var pixels = pixelData.DetachPixelData();
            for (int i = 0; i < pixels.Length; i += 4)
            {
                byte a = pixels[i + 3];
                if (a > 0)
                {
                    pixels[i + 0] = (byte)(tb * a / 255);
                    pixels[i + 1] = (byte)(tg * a / 255);
                    pixels[i + 2] = (byte)(tr * a / 255);
                }
            }

            using var outStream = new InMemoryRandomAccessStream();
            var encoder = await BitmapEncoder.CreateAsync(BitmapEncoder.PngEncoderId, outStream);
            encoder.SetPixelData(
                BitmapPixelFormat.Bgra8,
                BitmapAlphaMode.Premultiplied,
                decoder.PixelWidth,
                decoder.PixelHeight,
                96,
                96,
                pixels);
            await encoder.FlushAsync();

            var outBuffer = new byte[outStream.Size];
            outStream.Seek(0);
            await outStream.ReadAsync(outBuffer.AsBuffer(), (uint)outBuffer.Length, InputStreamOptions.None);
            var uri = $"data:image/png;base64,{Convert.ToBase64String(outBuffer)}";
            TintedIconCache[key] = uri;
            return uri;
        }
        catch
        {
            return GetBundledIconDataUri(relativePath);
        }
    }

    public static string GetBundledIconDataUri(string relativePath)
    {
        return BundledIconCache.GetOrAdd(relativePath, path =>
        {
            var fullPath = Path.Combine(AppContext.BaseDirectory, path);
            if (!File.Exists(fullPath))
            {
                return string.Empty;
            }

            var bytes = File.ReadAllBytes(fullPath);
            return $"data:image/png;base64,{Convert.ToBase64String(bytes)}";
        });
    }

    public static async Task<string> CreateProgressBarDataUriAsync(double percent, bool isDarkTheme, string? accentHex = null)
    {
        const uint width = 200;
        const uint height = 4;

        percent = Math.Clamp(percent, 0.0, 100.0);
        int fillWidth = (int)Math.Round(width * (percent / 100.0));

        // BGRA8 premultiplied pixels:
        // Filled: accent color (default #1DB954)
        // Track: #33FFFFFF (dark mode) or #33000000 (light mode)
        var (fillR, fillG, fillB) = ParseHexRgb(accentHex);
        byte trackRgb = isDarkTheme ? (byte)0x33 : (byte)0x00;
        byte[] pixels = new byte[width * height * 4];
        for (int y = 0; y < height; y++)
        {
            for (int x = 0; x < width; x++)
            {
                int idx = (y * (int)width + x) * 4;
                if (x < fillWidth)
                {
                    pixels[idx + 0] = fillB;
                    pixels[idx + 1] = fillG;
                    pixels[idx + 2] = fillR;
                    pixels[idx + 3] = 0xFF;
                }
                else
                {
                    pixels[idx + 0] = trackRgb;
                    pixels[idx + 1] = trackRgb;
                    pixels[idx + 2] = trackRgb;
                    pixels[idx + 3] = 0x33;
                }
            }
        }

        using var outStream = new InMemoryRandomAccessStream();
        var encoder = await BitmapEncoder.CreateAsync(BitmapEncoder.PngEncoderId, outStream);
        encoder.SetPixelData(
            BitmapPixelFormat.Bgra8,
            BitmapAlphaMode.Premultiplied,
            width,
            height,
            96,
            96,
            pixels);
        await encoder.FlushAsync();

        var buffer = new byte[outStream.Size];
        outStream.Seek(0);
        await outStream.ReadAsync(buffer.AsBuffer(), (uint)buffer.Length, InputStreamOptions.None);
        return $"data:image/png;base64,{Convert.ToBase64String(buffer)}";
    }

    public static async Task<string> CreateRoundedArtworkDataUriAsync(string imageUrl)
    {
        if (string.IsNullOrWhiteSpace(imageUrl) || imageUrl.StartsWith("data:", StringComparison.OrdinalIgnoreCase))
        {
            return imageUrl;
        }

        if (RoundedArtCache.TryGetValue(imageUrl, out var cached))
        {
            return cached;
        }

        try
        {
            var bytes = await Http.GetByteArrayAsync(imageUrl);
            using var inStream = new InMemoryRandomAccessStream();
            await inStream.WriteAsync(bytes.AsBuffer());
            inStream.Seek(0);

            var decoder = await BitmapDecoder.CreateAsync(inStream);
            const uint size = 180;
            var transform = new BitmapTransform
            {
                ScaledWidth = size,
                ScaledHeight = size,
                InterpolationMode = BitmapInterpolationMode.Fant
            };

            var pixelData = await decoder.GetPixelDataAsync(
                BitmapPixelFormat.Bgra8,
                BitmapAlphaMode.Premultiplied,
                transform,
                ExifOrientationMode.RespectExifOrientation,
                ColorManagementMode.DoNotColorManage);

            var pixels = pixelData.DetachPixelData();
            const float radius = 34f;
            const float limit = size - 1f;

            for (int y = 0; y < size; y++)
            {
                for (int x = 0; x < size; x++)
                {
                    float dx = MathF.Max(0f, MathF.Max(radius - x, x - (limit - radius)));
                    float dy = MathF.Max(0f, MathF.Max(radius - y, y - (limit - radius)));
                    if (dx > 0f && dy > 0f)
                    {
                        float dist = MathF.Sqrt(dx * dx + dy * dy);
                        float alpha = Math.Clamp(radius + 0.5f - dist, 0f, 1f);
                        if (alpha < 1f)
                        {
                            int idx = (y * (int)size + x) * 4;
                            pixels[idx + 0] = (byte)(pixels[idx + 0] * alpha);
                            pixels[idx + 1] = (byte)(pixels[idx + 1] * alpha);
                            pixels[idx + 2] = (byte)(pixels[idx + 2] * alpha);
                            pixels[idx + 3] = (byte)(pixels[idx + 3] * alpha);
                        }
                    }
                }
            }

            using var outStream = new InMemoryRandomAccessStream();
            var encoder = await BitmapEncoder.CreateAsync(BitmapEncoder.PngEncoderId, outStream);
            encoder.SetPixelData(
                BitmapPixelFormat.Bgra8,
                BitmapAlphaMode.Premultiplied,
                size,
                size,
                96,
                96,
                pixels);
            await encoder.FlushAsync();

            var outBuffer = new byte[outStream.Size];
            outStream.Seek(0);
            await outStream.ReadAsync(outBuffer.AsBuffer(), (uint)outBuffer.Length, InputStreamOptions.None);
            var dataUri = $"data:image/png;base64,{Convert.ToBase64String(outBuffer)}";
            RoundedArtCache[imageUrl] = dataUri;
            return dataUri;
        }
        catch
        {
            return imageUrl;
        }
    }
}
