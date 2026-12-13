using System.Buffers.Binary;
using TrackTap.Core.Capture;

namespace TrackTap.Core.Storage;

/// <summary>Where a WAV file's PCM data is, and its format.</summary>
public sealed record WavInfo(string Path, int FormatTag, int Channels, int SampleRate, int BitsPerSample, long DataOffset, long DataBytes)
{
    public int BlockAlign => Channels * BitsPerSample / 8;

    public long Frames => DataBytes / BlockAlign;

    public bool IsCaptureFormat =>
        FormatTag == 1 && Channels == CaptureFormat.Channels && SampleRate == CaptureFormat.SampleRate && BitsPerSample == CaptureFormat.BitsPerSample;
}

/// <summary>Canonical 44-byte WAV headers, and a reader that walks a file's RIFF chunks.</summary>
public static class WavFile
{
    public const int CanonicalHeaderBytes = 44;

    /// <summary>Writes a canonical header for <see cref="CaptureFormat"/> PCM with <paramref name="dataBytes"/> of data.</summary>
    public static void WriteCanonicalHeader(Span<byte> header, long dataBytes)
    {
        if (dataBytes > uint.MaxValue - 36) throw new ArgumentOutOfRangeException(nameof(dataBytes), "A WAV file can't hold more than 4 GB.");
        "RIFF"u8.CopyTo(header);
        BinaryPrimitives.WriteUInt32LittleEndian(header[4..], (uint)(36 + dataBytes));
        "WAVE"u8.CopyTo(header[8..]);
        "fmt "u8.CopyTo(header[12..]);
        BinaryPrimitives.WriteUInt32LittleEndian(header[16..], 16);
        BinaryPrimitives.WriteUInt16LittleEndian(header[20..], 1); // PCM
        BinaryPrimitives.WriteUInt16LittleEndian(header[22..], CaptureFormat.Channels);
        BinaryPrimitives.WriteUInt32LittleEndian(header[24..], CaptureFormat.SampleRate);
        BinaryPrimitives.WriteUInt32LittleEndian(header[28..], CaptureFormat.BytesPerSecond);
        BinaryPrimitives.WriteUInt16LittleEndian(header[32..], CaptureFormat.BlockAlign);
        BinaryPrimitives.WriteUInt16LittleEndian(header[34..], CaptureFormat.BitsPerSample);
        "data"u8.CopyTo(header[36..]);
        BinaryPrimitives.WriteUInt32LittleEndian(header[40..], (uint)dataBytes);
    }

    /// <summary>Finds the format and the data chunk.</summary>
    /// <param name="trustFileLength">
    /// Take the data's size from the file's length rather than the header. Right for the engine's chunk files, whose
    /// data runs to the end of the file and whose header can be up to a second stale after a crash.
    /// </param>
    public static WavInfo Read(string path, bool trustFileLength = false)
    {
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        return Read(stream, path, trustFileLength);
    }

    public static WavInfo Read(Stream stream, string path, bool trustFileLength)
    {
        Span<byte> riff = stackalloc byte[12];
        stream.Position = 0;
        stream.ReadExactly(riff);
        if (!riff[..4].SequenceEqual("RIFF"u8) || !riff[8..12].SequenceEqual("WAVE"u8))
            throw new InvalidDataException($"{path} is not a WAV file.");

        int formatTag = 0, channels = 0, sampleRate = 0, bits = 0;
        Span<byte> chunkHeader = stackalloc byte[8];
        Span<byte> fmt = stackalloc byte[16];
        Span<byte> extensible = stackalloc byte[10];
        long position = 12;
        while (position + 8 <= stream.Length)
        {
            stream.Position = position;
            stream.ReadExactly(chunkHeader);
            uint size = BinaryPrimitives.ReadUInt32LittleEndian(chunkHeader[4..]);
            long body = position + 8;
            if (chunkHeader[..4].SequenceEqual("fmt "u8))
            {
                stream.ReadExactly(fmt);
                formatTag = BinaryPrimitives.ReadUInt16LittleEndian(fmt);
                channels = BinaryPrimitives.ReadUInt16LittleEndian(fmt[2..]);
                sampleRate = (int)BinaryPrimitives.ReadUInt32LittleEndian(fmt[4..]);
                bits = BinaryPrimitives.ReadUInt16LittleEndian(fmt[14..]);
                if (formatTag == 0xFFFE && size >= 40)
                {
                    // WAVE_FORMAT_EXTENSIBLE: the real tag is the first two bytes of the subformat GUID.
                    stream.ReadExactly(extensible);
                    formatTag = BinaryPrimitives.ReadUInt16LittleEndian(extensible[8..]);
                }
            }
            else if (chunkHeader[..4].SequenceEqual("data"u8))
            {
                if (channels == 0) throw new InvalidDataException($"{path} has no fmt chunk before its data.");
                long available = stream.Length - body;
                long dataBytes = trustFileLength || size == 0 || size > available ? available : size;
                int blockAlign = channels * bits / 8;
                dataBytes -= dataBytes % blockAlign;
                return new WavInfo(path, formatTag, channels, sampleRate, bits, body, dataBytes);
            }
            position = body + size + (size & 1);
        }
        throw new InvalidDataException($"{path} has no data chunk.");
    }
}

/// <summary>
/// Writes <see cref="CaptureFormat"/> PCM with a canonical 44-byte header. <see cref="Flush"/> rewrites the RIFF
/// sizes, so the file is a valid WAV up to the last flush even if the process dies.
/// </summary>
public sealed class PcmWavWriter : IDisposable
{
    private static readonly byte[] Zeros = new byte[64 * 1024];
    private readonly FileStream _stream;
    private readonly byte[] _header = new byte[WavFile.CanonicalHeaderBytes];
    private long _dataBytes;
    private bool _disposed;

    /// <summary>Creates the file; an existing file is never overwritten.</summary>
    public PcmWavWriter(string path)
    {
        Path = path;
        _stream = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.Read | FileShare.Delete, 64 * 1024);
        WavFile.WriteCanonicalHeader(_header, 0);
        _stream.Write(_header);
        // Out of the buffer at once: a reader that finds the file must find its header too.
        _stream.Flush();
    }

    public string Path { get; }

    public long DataBytes => _dataBytes;

    public long Frames => _dataBytes / CaptureFormat.BlockAlign;

    public void Write(ReadOnlySpan<byte> pcm)
    {
        _stream.Write(pcm);
        _dataBytes += pcm.Length;
    }

    public void WriteSilence(int bytes)
    {
        while (bytes > 0)
        {
            int n = Math.Min(bytes, Zeros.Length);
            Write(Zeros.AsSpan(0, n));
            bytes -= n;
        }
    }

    /// <summary>Rewrites the header's sizes and hands everything written so far to the operating system.</summary>
    public void Flush(bool toDisk = false)
    {
        long end = _stream.Position;
        WavFile.WriteCanonicalHeader(_header, _dataBytes);
        _stream.Position = 0;
        _stream.Write(_header);
        _stream.Position = end;
        _stream.Flush(toDisk);
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        try
        {
            Flush();
        }
        finally
        {
            _stream.Dispose();
        }
    }
}
