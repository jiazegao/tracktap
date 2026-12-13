using System.Text;

namespace TrackTap.Core.Mp3;

/// <summary>
/// An MP3 file's structure, read without decoding: the ID3v2 tag, the Info/Xing frame with its LAME extension, and
/// every MPEG-1 Layer III frame after it. Used to check the encoder's output and the gapless data.
/// </summary>
public sealed record Mp3Info
{
    public const int SamplesPerFrame = 1152;

    private static readonly int[] Mpeg1Layer3Kbps = [0, 32, 40, 48, 56, 64, 80, 96, 112, 128, 160, 192, 224, 256, 320, 0];
    private static readonly int[] Mpeg1Rates = [44100, 48000, 32000, 0];

    /// <summary>ID3v2's major version (3 or 4), or 0 without a tag.</summary>
    public int Id3v2Version { get; init; }

    /// <summary>Bytes before the audio: the ID3v2 tag with its header and padding.</summary>
    public long AudioStart { get; init; }

    /// <summary>"Info" (constant bitrate) or "Xing" (VBR), or null if the first frame has neither.</summary>
    public string? InfoTag { get; init; }

    /// <summary>The LAME extension's encoder string, such as "LAME3.100".</summary>
    public string? Encoder { get; init; }

    /// <summary>The frame count the Info/Xing frame records.</summary>
    public int? TagFrames { get; init; }

    public int? EncoderDelay { get; init; }

    public int? Padding { get; init; }

    /// <summary>MPEG frames walked after the Info/Xing frame (or from the start, without one).</summary>
    public int AudioFrames { get; init; }

    public int SampleRate { get; init; }

    public int MinKbps { get; init; }

    public int MaxKbps { get; init; }

    /// <summary>True if any frame is mono; this encoder always writes joint stereo.</summary>
    public bool AnyMono { get; init; }

    public bool HasId3v1 { get; init; }

    /// <summary>Bytes after the last frame that aren't a frame or an ID3v1 tag.</summary>
    public long TrailingBytes { get; init; }

    /// <summary>The samples a gapless decoder plays: the frames' samples less the delay and padding.</summary>
    public long? Samples => EncoderDelay is { } d && Padding is { } p ? (long)AudioFrames * SamplesPerFrame - d - p : null;

    public static Mp3Info Read(string path) => Read(File.ReadAllBytes(path));

    public static Mp3Info Read(ReadOnlySpan<byte> data)
    {
        int version = 0;
        long at = 0;
        if (data.Length >= 10 && data[0] == 'I' && data[1] == 'D' && data[2] == '3')
        {
            version = data[3];
            long size = (data[6] << 21) | (data[7] << 14) | (data[8] << 7) | data[9];
            bool footer = (data[5] & 0x10) != 0;
            at = 10 + size + (footer ? 10 : 0);
        }
        bool id3v1 = data.Length >= 128 && data[^128] == 'T' && data[^127] == 'A' && data[^126] == 'G';
        long end = data.Length - (id3v1 ? 128 : 0);

        string? infoTag = null, encoder = null;
        int? tagFrames = null, delay = null, padding = null;
        int frames = 0, rate = 0, minKbps = int.MaxValue, maxKbps = 0;
        bool mono = false, first = true;
        long pos = at;
        while (pos + 4 <= end && TryHeader(data[(int)pos..], out int length, out int kbps, out int sampleRate, out bool isMono))
        {
            if (pos + length > end) break;
            if (first)
            {
                first = false;
                rate = sampleRate;
                if (ReadInfoFrame(data.Slice((int)pos, length), isMono, out infoTag, out tagFrames, out encoder, out delay, out padding))
                {
                    pos += length;
                    continue;
                }
            }
            frames++;
            minKbps = Math.Min(minKbps, kbps);
            maxKbps = Math.Max(maxKbps, kbps);
            mono |= isMono;
            pos += length;
        }

        return new Mp3Info
        {
            Id3v2Version = version,
            AudioStart = at,
            InfoTag = infoTag,
            Encoder = encoder,
            TagFrames = tagFrames,
            EncoderDelay = delay,
            Padding = padding,
            AudioFrames = frames,
            SampleRate = rate,
            MinKbps = frames == 0 ? 0 : minKbps,
            MaxKbps = maxKbps,
            AnyMono = mono,
            HasId3v1 = id3v1,
            TrailingBytes = Math.Max(0, end - pos),
        };
    }

    /// <summary>Parses an MPEG-1 Layer III frame header.</summary>
    private static bool TryHeader(ReadOnlySpan<byte> b, out int length, out int kbps, out int sampleRate, out bool mono)
    {
        length = kbps = sampleRate = 0;
        mono = false;
        if (b.Length < 4 || b[0] != 0xFF || (b[1] & 0xE0) != 0xE0) return false;
        int versionBits = (b[1] >> 3) & 3, layerBits = (b[1] >> 1) & 3;
        if (versionBits != 3 || layerBits != 1) return false; // MPEG-1, Layer III
        kbps = Mpeg1Layer3Kbps[(b[2] >> 4) & 0xF];
        sampleRate = Mpeg1Rates[(b[2] >> 2) & 3];
        if (kbps == 0 || sampleRate == 0) return false;
        int pad = (b[2] >> 1) & 1;
        mono = ((b[3] >> 6) & 3) == 3;
        length = 144 * kbps * 1000 / sampleRate + pad;
        return true;
    }

    /// <summary>Reads an Info/Xing frame and its LAME extension (layout from the LAME tag specification).</summary>
    private static bool ReadInfoFrame(ReadOnlySpan<byte> frame, bool mono, out string? tag, out int? frames, out string? encoder, out int? delay, out int? padding)
    {
        tag = encoder = null;
        frames = delay = padding = null;
        int at = 4 + (mono ? 17 : 32); // header, then MPEG-1 side information
        if (frame.Length < at + 8) return false;
        string id = Encoding.ASCII.GetString(frame.Slice(at, 4));
        if (id is not ("Info" or "Xing")) return false;
        tag = id;
        int flags = ReadInt32(frame, at + 4);
        int p = at + 8;
        if ((flags & 1) != 0) { frames = ReadInt32(frame, p); p += 4; }
        if ((flags & 2) != 0) p += 4;   // byte count
        if ((flags & 4) != 0) p += 100; // seek table
        if ((flags & 8) != 0) p += 4;   // quality
        if (frame.Length >= p + 24)
        {
            var version = frame.Slice(p, 9);
            if (version[0] is (byte)'L' or (byte)'G') // LAME, or GOGO/other encoders using the same extension
            {
                encoder = Encoding.ASCII.GetString(version).TrimEnd('\0', ' ');
                delay = (frame[p + 21] << 4) | (frame[p + 22] >> 4);
                padding = ((frame[p + 22] & 0x0F) << 8) | frame[p + 23];
            }
        }
        return true;
    }

    private static int ReadInt32(ReadOnlySpan<byte> b, int at) => (b[at] << 24) | (b[at + 1] << 16) | (b[at + 2] << 8) | b[at + 3];
}
