using System.Buffers.Binary;
using TrackTap.Core.Capture;

namespace TrackTap.Core.Storage;

/// <summary>One captured packet, placed in the recording session (40 bytes in a chunk's .idx file).</summary>
/// <param name="SessionFrame">Session frame of the packet's first frame. Session frames count from 0 across all streams.</param>
/// <param name="Stream">The capture stream's number within the session.</param>
/// <param name="QpcPositionHns">u64QPCPosition (100 ns), or 0 if the engine gave none.</param>
/// <param name="ReceivedHns">QPC time (100 ns) when GetBuffer returned the packet.</param>
public readonly record struct PacketRecord(
    long SessionFrame, int Frames, PacketFlags Flags, int Stream, long QpcPositionHns, long ReceivedHns, ulong DevicePosition)
{
    public long EndFrame => SessionFrame + Frames;

    public bool HasTimestamp => QpcPositionHns != 0 && (Flags & PacketFlags.TimestampError) == 0;
}

/// <summary>
/// The .idx format: a 32-byte header ("TTAPIDX1", version, record size, the chunk's first session frame), then
/// fixed 40-byte little-endian records in session-frame order.
/// </summary>
public static class PacketIndexFormat
{
    public const int Version = 1;
    public const int HeaderBytes = 32;
    public const int RecordBytes = 40;

    public static ReadOnlySpan<byte> Magic => "TTAPIDX1"u8;

    public static void WriteHeader(Span<byte> header, long firstSessionFrame)
    {
        header[..HeaderBytes].Clear();
        Magic.CopyTo(header);
        BinaryPrimitives.WriteInt32LittleEndian(header[8..], Version);
        BinaryPrimitives.WriteInt32LittleEndian(header[12..], RecordBytes);
        BinaryPrimitives.WriteInt64LittleEndian(header[16..], firstSessionFrame);
    }

    /// <summary>Checks the header and returns the chunk's first session frame.</summary>
    public static long ReadHeader(ReadOnlySpan<byte> header, string path)
    {
        if (header.Length < HeaderBytes || !header[..8].SequenceEqual(Magic))
            throw new InvalidDataException($"{path} is not a packet index.");
        int version = BinaryPrimitives.ReadInt32LittleEndian(header[8..]);
        int recordBytes = BinaryPrimitives.ReadInt32LittleEndian(header[12..]);
        if (version != Version || recordBytes != RecordBytes)
            throw new InvalidDataException($"{path} has index version {version} with {recordBytes}-byte records; expected {Version} and {RecordBytes}.");
        return BinaryPrimitives.ReadInt64LittleEndian(header[16..]);
    }

    public static void WriteRecord(Span<byte> dest, in PacketRecord r)
    {
        if ((uint)r.Stream > ushort.MaxValue) throw new ArgumentOutOfRangeException(nameof(r), "Stream numbers above 65535 don't fit the index.");
        BinaryPrimitives.WriteInt64LittleEndian(dest, r.SessionFrame);
        BinaryPrimitives.WriteInt32LittleEndian(dest[8..], r.Frames);
        BinaryPrimitives.WriteUInt16LittleEndian(dest[12..], (ushort)r.Flags);
        BinaryPrimitives.WriteUInt16LittleEndian(dest[14..], (ushort)r.Stream);
        BinaryPrimitives.WriteInt64LittleEndian(dest[16..], r.QpcPositionHns);
        BinaryPrimitives.WriteInt64LittleEndian(dest[24..], r.ReceivedHns);
        BinaryPrimitives.WriteUInt64LittleEndian(dest[32..], r.DevicePosition);
    }

    public static PacketRecord ReadRecord(ReadOnlySpan<byte> src) => new(
        BinaryPrimitives.ReadInt64LittleEndian(src),
        BinaryPrimitives.ReadInt32LittleEndian(src[8..]),
        (PacketFlags)BinaryPrimitives.ReadUInt16LittleEndian(src[12..]),
        BinaryPrimitives.ReadUInt16LittleEndian(src[14..]),
        BinaryPrimitives.ReadInt64LittleEndian(src[16..]),
        BinaryPrimitives.ReadInt64LittleEndian(src[24..]),
        BinaryPrimitives.ReadUInt64LittleEndian(src[32..]));
}

/// <summary>Appends packet records to a chunk's .idx file.</summary>
public sealed class PacketIndexWriter : IDisposable
{
    private readonly FileStream _stream;
    private readonly byte[] _record = new byte[PacketIndexFormat.RecordBytes];
    private bool _disposed;

    /// <summary>Creates the file; an existing file is never overwritten.</summary>
    public PacketIndexWriter(string path, long firstSessionFrame)
    {
        Path = path;
        FirstSessionFrame = firstSessionFrame;
        _stream = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.Read | FileShare.Delete, 16 * 1024);
        Span<byte> header = stackalloc byte[PacketIndexFormat.HeaderBytes];
        PacketIndexFormat.WriteHeader(header, firstSessionFrame);
        _stream.Write(header);
        // Out of the buffer at once: a reader that finds the file must find its header too.
        _stream.Flush();
    }

    public string Path { get; }

    public long FirstSessionFrame { get; }

    public long Count { get; private set; }

    public void Append(in PacketRecord record)
    {
        PacketIndexFormat.WriteRecord(_record, record);
        _stream.Write(_record);
        Count++;
    }

    public void Flush(bool toDisk = false) => _stream.Flush(toDisk);

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _stream.Dispose();
    }
}

public static class PacketIndexReader
{
    /// <summary>Reads the header and returns the chunk's first session frame.</summary>
    public static long ReadFirstSessionFrame(string path)
    {
        using var stream = OpenShared(path);
        Span<byte> header = stackalloc byte[PacketIndexFormat.HeaderBytes];
        stream.ReadExactly(header);
        return PacketIndexFormat.ReadHeader(header, path);
    }

    /// <summary>Reads every complete record. A torn last record, left by a crash, is ignored.</summary>
    public static List<PacketRecord> ReadAll(string path)
    {
        using var stream = OpenShared(path);
        Span<byte> header = stackalloc byte[PacketIndexFormat.HeaderBytes];
        stream.ReadExactly(header);
        PacketIndexFormat.ReadHeader(header, path);

        long count = (stream.Length - PacketIndexFormat.HeaderBytes) / PacketIndexFormat.RecordBytes;
        var records = new List<PacketRecord>((int)Math.Min(count, int.MaxValue));
        var buffer = new byte[PacketIndexFormat.RecordBytes * 1024];
        long remaining = count;
        while (remaining > 0)
        {
            int n = (int)Math.Min(remaining, 1024);
            var span = buffer.AsSpan(0, n * PacketIndexFormat.RecordBytes);
            stream.ReadExactly(span);
            for (int i = 0; i < n; i++)
                records.Add(PacketIndexFormat.ReadRecord(span.Slice(i * PacketIndexFormat.RecordBytes, PacketIndexFormat.RecordBytes)));
            remaining -= n;
        }
        return records;
    }

    private static FileStream OpenShared(string path) =>
        new(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
}
