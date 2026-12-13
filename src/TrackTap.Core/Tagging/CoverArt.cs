using System.Runtime.InteropServices.WindowsRuntime;
using Windows.Graphics.Imaging;
using Windows.Storage.Streams;

namespace TrackTap.Core.Tagging;

/// <summary>The picture embedded in an MP3: always a baseline JPEG.</summary>
/// <param name="Source">The original's format and size, for example "jpeg 800x800, 161 KB".</param>
/// <param name="Reencoded">False if the original was embedded as it was.</param>
public sealed record CoverImage(byte[] Bytes, int Width, int Height, string Source, bool Reencoded)
{
    public const string MimeType = "image/jpeg";

    public override string ToString() => Reencoded
        ? $"{Source} -> jpeg {Width}x{Height}, {Bytes.Length / 1024.0:F0} KB"
        : $"{Source}, as is";
}

/// <summary>
/// Makes the cover to embed from SMTC's thumbnail (docs/architecture.md, "Tags"): a baseline JPEG no larger than
/// 600 pixels and about 200 KB, scaled with Windows' own imaging (WIC).
/// </summary>
public static class CoverArt
{
    public const int MaxSide = 600;
    public const int MaxBytes = 200 * 1024;

    private static readonly double[] Qualities = [0.90, 0.80, 0.70];

    /// <summary>The cover to embed, or null if there is none or it can't be decoded.</summary>
    public static CoverImage? Prepare(byte[]? image)
    {
        if (image is not { Length: > 0 }) return null;
        var info = Inspect(image);
        if (info.Format == "jpeg" && !info.Progressive && info.Width is > 0 and <= MaxSide && info.Height is > 0 and <= MaxSide && image.Length <= MaxBytes)
            return new CoverImage(image, info.Width.Value, info.Height.Value, Describe(info, image.Length), Reencoded: false);
        try
        {
            return Reencode(image, Describe(info, image.Length));
        }
        catch (Exception)
        {
            // Not an image Windows can decode (WIC fails with a COM error); the song is written without a cover.
            return null;
        }
    }

    /// <summary>The format, size and, for a JPEG, whether it is progressive, from the file's header.</summary>
    public static (string Format, int? Width, int? Height, bool Progressive) Inspect(ReadOnlySpan<byte> image)
    {
        if (image.Length >= 24 && image[0] == 0x89 && image[1] == 'P' && image[2] == 'N' && image[3] == 'G')
            return ("png", BigEndian32(image, 16), BigEndian32(image, 20), false);
        if (image.Length >= 4 && image[0] == 0xFF && image[1] == 0xD8)
        {
            int i = 2;
            while (i + 9 < image.Length)
            {
                if (image[i] != 0xFF) break;
                byte marker = image[i + 1];
                if (marker == 0xFF) { i++; continue; } // fill byte
                int length = (image[i + 2] << 8) | image[i + 3];
                // Start-of-frame markers C0–CF, except C4 (Huffman tables), C8 (reserved) and CC (arithmetic coding).
                if (marker is >= 0xC0 and <= 0xCF and not 0xC4 and not 0xC8 and not 0xCC)
                {
                    bool progressive = marker is 0xC2 or 0xC6 or 0xCA or 0xCE;
                    return ("jpeg", (image[i + 7] << 8) | image[i + 8], (image[i + 5] << 8) | image[i + 6], progressive);
                }
                i += 2 + length;
            }
            return ("jpeg", null, null, false);
        }
        return ("unknown", null, null, false);
    }

    private static CoverImage Reencode(byte[] image, string source)
    {
        using var input = new InMemoryRandomAccessStream();
        Write(input, image);
        var decoder = Await(BitmapDecoder.CreateAsync(input));
        uint width = decoder.PixelWidth, height = decoder.PixelHeight;
        if (width == 0 || height == 0) throw new ArgumentException("The image is empty.");

        // Real covers fit at 600 px and quality 0.90; noisy pictures may need a lower quality or a smaller size.
        byte[] jpeg = [];
        uint w = 0, h = 0;
        foreach (int side in Sides)
        {
            double scale = Math.Min(1.0, side / (double)Math.Max(width, height));
            w = Math.Max(1, (uint)Math.Round(width * scale));
            h = Math.Max(1, (uint)Math.Round(height * scale));
            byte[] pixels = Pixels(decoder, w, h);
            foreach (double quality in Qualities)
            {
                jpeg = EncodeJpeg(pixels, w, h, quality);
                if (jpeg.Length <= MaxBytes) return new CoverImage(jpeg, (int)w, (int)h, source, Reencoded: true);
            }
        }
        return new CoverImage(jpeg, (int)w, (int)h, source, Reencoded: true);
    }

    private static readonly int[] Sides = [MaxSide, 500, 400];

    /// <summary>The image scaled to <paramref name="w"/> × <paramref name="h"/> with the Fant filter, as BGRA with transparency flattened onto white.</summary>
    private static byte[] Pixels(BitmapDecoder decoder, uint w, uint h)
    {
        var transform = new BitmapTransform { ScaledWidth = w, ScaledHeight = h, InterpolationMode = BitmapInterpolationMode.Fant };
        var pixelData = Await(decoder.GetPixelDataAsync(BitmapPixelFormat.Bgra8, BitmapAlphaMode.Premultiplied, transform,
            ExifOrientationMode.IgnoreExifOrientation, ColorManagementMode.ColorManageToSRgb));
        byte[] pixels = pixelData.DetachPixelData();
        // Premultiplied colour + (1 − alpha) × white.
        for (int i = 0; i < pixels.Length; i += 4)
        {
            int clear = 255 - pixels[i + 3];
            if (clear == 0) continue;
            pixels[i] = (byte)Math.Min(255, pixels[i] + clear);
            pixels[i + 1] = (byte)Math.Min(255, pixels[i + 1] + clear);
            pixels[i + 2] = (byte)Math.Min(255, pixels[i + 2] + clear);
            pixels[i + 3] = 255;
        }
        return pixels;
    }

    private static byte[] EncodeJpeg(byte[] pixels, uint width, uint height, double quality)
    {
        using var output = new InMemoryRandomAccessStream();
        var options = new BitmapPropertySet { ["ImageQuality"] = new BitmapTypedValue((float)quality, Windows.Foundation.PropertyType.Single) };
        var encoder = Await(BitmapEncoder.CreateAsync(BitmapEncoder.JpegEncoderId, output, options));
        encoder.SetPixelData(BitmapPixelFormat.Bgra8, BitmapAlphaMode.Ignore, width, height, 96, 96, pixels);
        Await(encoder.FlushAsync());
        var bytes = new byte[output.Size];
        using var reader = new DataReader(output.GetInputStreamAt(0));
        Await(reader.LoadAsync((uint)output.Size));
        reader.ReadBytes(bytes);
        return bytes;
    }

    private static void Write(InMemoryRandomAccessStream stream, byte[] bytes)
    {
        Await(stream.WriteAsync(bytes.AsBuffer()));
        stream.Seek(0);
    }

    private static string Describe((string Format, int? Width, int? Height, bool Progressive) info, int bytes) =>
        $"{info.Format}{(info.Progressive ? " (progressive)" : "")} {(info.Width is { } w && info.Height is { } h ? $"{w}x{h}" : "?")}, {bytes / 1024.0:F0} KB";

    private static int BigEndian32(ReadOnlySpan<byte> b, int at) => (b[at] << 24) | (b[at + 1] << 16) | (b[at + 2] << 8) | b[at + 3];

    // The WinRT calls are awaited synchronously: this runs on the exporter's worker thread, which has no
    // synchronization context to deadlock on.
    private static T Await<T>(Windows.Foundation.IAsyncOperation<T> operation) => operation.AsTask().GetAwaiter().GetResult();

    private static void Await(Windows.Foundation.IAsyncAction action) => action.AsTask().GetAwaiter().GetResult();

    private static uint Await(Windows.Foundation.IAsyncOperationWithProgress<uint, uint> operation) => operation.AsTask().GetAwaiter().GetResult();
}
