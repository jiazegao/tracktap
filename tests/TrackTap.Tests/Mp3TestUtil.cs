using System.Runtime.InteropServices;
using System.Runtime.InteropServices.WindowsRuntime;
using System.Text;
using TrackTap.Core.Capture;
using TrackTap.Core.Mp3;
using TrackTap.Core.Segmenting;
using Windows.Graphics.Imaging;
using Windows.Storage.Streams;

namespace TrackTap.Tests;

internal static class Signal
{
    /// <summary>Interleaved stereo: a sine on the left, the same sine at a third of the level on the right.</summary>
    public static short[] Tone(int frames, double hz = 1000, double amplitude = 0.25)
    {
        var samples = new short[frames * CaptureFormat.Channels];
        for (int i = 0; i < frames; i++)
        {
            double s = amplitude * 32767 * Math.Sin(2 * Math.PI * hz * i / CaptureFormat.SampleRate);
            samples[2 * i] = (short)Math.Round(s);
            samples[2 * i + 1] = (short)Math.Round(s / 3);
        }
        return samples;
    }

    /// <summary>Encodes a tone of <paramref name="frames"/> frames to <paramref name="path"/>.</summary>
    public static Mp3EncodeResult EncodeTone(string path, int frames, Mp3Settings? settings = null)
    {
        using var file = File.Create(path);
        return Mp3Encoder.Encode(new MemoryAudioSource(Tone(frames)), [new FrameRange(0, frames)], file, settings ?? Mp3Settings.Default);
    }
}

/// <summary>Decodes an MP3 with the decoder in LAME's own DLL, to measure how loud it came out.</summary>
internal static class Mp3Decoder
{
    private const string Library = "libmp3lame.64.dll";

    /// <summary>The left channel's RMS level in dB (0 = full scale), over the middle half of the file, clear of its start and end.</summary>
    public static double LeftLevelDb(byte[] mp3)
    {
        var samples = new List<short>();
        short[] left = new short[16 * 1152], right = new short[16 * 1152];
        IntPtr decoder = hip_decode_init();
        // The decoder wants the file in small pieces: each call takes one and returns the samples it can decode by then.
        foreach (byte[] piece in mp3.Chunk(1024))
        {
            int count = hip_decode(decoder, piece, (nuint)piece.Length, left, right);
            Assert.InRange(count, 0, left.Length);
            samples.AddRange(left.AsSpan(0, count));
        }
        hip_decode_exit(decoder);
        Assert.True(samples.Count > 4 * 1152, $"Only {samples.Count} samples were decoded.");
        var middle = CollectionsMarshal.AsSpan(samples).Slice(samples.Count / 4, samples.Count / 2);
        double sum = 0;
        foreach (short s in middle) sum += (double)s * s;
        return 10 * Math.Log10(sum / middle.Length / (32768.0 * 32768.0));
    }

    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
    private static extern IntPtr hip_decode_init();

    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
    private static extern int hip_decode(IntPtr decoder, byte[] mp3, nuint length, [Out] short[] left, [Out] short[] right);

    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
    private static extern int hip_decode_exit(IntPtr decoder);
}

/// <summary>Pictures made with Windows' encoders, for the cover tests.</summary>
internal static class TestImages
{
    public static byte[] Jpeg(int width, int height, bool noise = false) => Encode(BitmapEncoder.JpegEncoderId, width, height, noise, alpha: false);

    public static byte[] Png(int width, int height, bool alpha = false) => Encode(BitmapEncoder.PngEncoderId, width, height, noise: false, alpha);

    private static byte[] Encode(Guid encoderId, int width, int height, bool noise, bool alpha)
    {
        var random = new Random(7);
        var pixels = new byte[width * height * 4];
        for (int y = 0; y < height; y++)
        {
            for (int x = 0; x < width; x++)
            {
                int i = (y * width + x) * 4;
                pixels[i] = (byte)(noise ? random.Next(256) : x * 255 / Math.Max(1, width - 1));     // blue
                pixels[i + 1] = (byte)(noise ? random.Next(256) : y * 255 / Math.Max(1, height - 1)); // green
                pixels[i + 2] = (byte)(noise ? random.Next(256) : 128);                              // red
                pixels[i + 3] = (byte)(alpha && x < width / 2 ? 0 : 255);
            }
        }
        using var stream = new InMemoryRandomAccessStream();
        var encoder = encoderId == BitmapEncoder.JpegEncoderId
            ? BitmapEncoder.CreateAsync(encoderId, stream, new BitmapPropertySet { ["ImageQuality"] = new BitmapTypedValue(0.95f, Windows.Foundation.PropertyType.Single) }).AsTask().GetAwaiter().GetResult()
            : BitmapEncoder.CreateAsync(encoderId, stream).AsTask().GetAwaiter().GetResult();
        encoder.SetPixelData(BitmapPixelFormat.Bgra8, alpha ? BitmapAlphaMode.Straight : BitmapAlphaMode.Ignore, (uint)width, (uint)height, 96, 96, pixels);
        encoder.FlushAsync().AsTask().GetAwaiter().GetResult();
        var bytes = new byte[stream.Size];
        using var reader = new DataReader(stream.GetInputStreamAt(0));
        reader.LoadAsync((uint)stream.Size).AsTask().GetAwaiter().GetResult();
        reader.ReadBytes(bytes);
        return bytes;
    }

    /// <summary>Decodes a picture's size and the colour of one pixel (B, G, R).</summary>
    public static (int Width, int Height, byte[] Pixel) Decode(byte[] image, int x, int y)
    {
        using var stream = new InMemoryRandomAccessStream();
        stream.WriteAsync(image.AsBuffer()).AsTask().GetAwaiter().GetResult();
        stream.Seek(0);
        var decoder = BitmapDecoder.CreateAsync(stream).AsTask().GetAwaiter().GetResult();
        var data = decoder.GetPixelDataAsync(BitmapPixelFormat.Bgra8, BitmapAlphaMode.Ignore, new BitmapTransform(),
            ExifOrientationMode.IgnoreExifOrientation, ColorManagementMode.DoNotColorManage).AsTask().GetAwaiter().GetResult();
        var pixels = data.DetachPixelData();
        int i = (int)(y * decoder.PixelWidth + x) * 4;
        return ((int)decoder.PixelWidth, (int)decoder.PixelHeight, [pixels[i], pixels[i + 1], pixels[i + 2]]);
    }
}

/// <summary>A raw ID3v2 reader, independent of TagLibSharp, to check what is actually in the file.</summary>
internal sealed class Id3Frames
{
    public sealed record Frame(string Id, byte[] Data)
    {
        /// <summary>A text frame's encoding byte: 0 ISO-8859-1, 1 UTF-16 with BOM.</summary>
        public int Encoding => Data.Length > 0 ? Data[0] : -1;

        public string Text => Encoding switch
        {
            0 => System.Text.Encoding.Latin1.GetString(Data, 1, Data.Length - 1).TrimEnd('\0'),
            1 => System.Text.Encoding.Unicode.GetString(Data, 1, Data.Length - 1).TrimStart('﻿').TrimEnd('\0'),
            _ => throw new InvalidDataException($"{Id} has encoding {Encoding}"),
        };
    }

    public int Version { get; private init; }

    public int Flags { get; private init; }

    public List<Frame> Frames { get; } = [];

    public IEnumerable<string> Ids => Frames.Select(f => f.Id);

    public Frame Get(string id) => Frames.Single(f => f.Id == id);

    public static Id3Frames Read(string path)
    {
        byte[] b = File.ReadAllBytes(path);
        if (b.Length < 10 || Encoding.ASCII.GetString(b, 0, 3) != "ID3") return new Id3Frames();
        int size = (b[6] << 21) | (b[7] << 14) | (b[8] << 7) | b[9];
        var result = new Id3Frames { Version = b[3], Flags = b[5] };
        int at = 10, end = 10 + size;
        while (at + 10 <= end && b[at] != 0)
        {
            string id = Encoding.ASCII.GetString(b, at, 4);
            // ID3v2.3 frame sizes are plain big-endian integers (v2.4's are synchsafe).
            int length = (b[at + 4] << 24) | (b[at + 5] << 16) | (b[at + 6] << 8) | b[at + 7];
            result.Frames.Add(new Frame(id, b[(at + 10)..(at + 10 + length)]));
            at += 10 + length;
        }
        return result;
    }
}
