using System.Buffers.Binary;
using System.Text.Json.Nodes;
using TrackTap.Core.Capture;
using TrackTap.Core.Storage;

namespace TrackTap.Tests;

public class WavFileTests
{
    [Fact]
    public void HeaderIsValidAfterEveryFlush()
    {
        using var dir = new TempDir();
        string path = dir.File("a.wav");
        using (var writer = new PcmWavWriter(path))
        {
            writer.Write(Pcm.Constant(1000, 1, 2));
            writer.Flush();
            var info = WavFile.Read(path);
            Assert.True(info.IsCaptureFormat);
            Assert.Equal(44, info.DataOffset);
            Assert.Equal(4000, info.DataBytes);

            writer.WriteSilence(500 * 4);
            Assert.Equal(1500, writer.Frames);
        }
        Assert.Equal(1500, WavFile.Read(path).Frames);
        Assert.Equal(44 + 6000, new FileInfo(path).Length);
    }

    [Fact]
    public void ANewFileHasItsHeaderAtOnce()
    {
        // A reader that finds the file while it is being written must find its header too, before any flush.
        using var dir = new TempDir();
        string path = dir.File("a.wav");
        using var writer = new PcmWavWriter(path);

        Assert.Equal(WavFile.CanonicalHeaderBytes, new FileInfo(path).Length);
        var info = WavFile.Read(path, trustFileLength: true);
        Assert.True(info.IsCaptureFormat);
        Assert.Equal(0, info.Frames);
    }

    [Fact]
    public void NeverOverwritesAFile()
    {
        using var dir = new TempDir();
        string path = dir.File("a.wav");
        File.WriteAllText(path, "keep me");
        Assert.Throws<IOException>(() => new PcmWavWriter(path));
        Assert.Equal("keep me", File.ReadAllText(path));
    }

    [Fact]
    public void ReaderCanTrustTheFileLengthOverAStaleHeader()
    {
        // What a crash leaves: data written after the last header update.
        using var dir = new TempDir();
        string path = dir.File("crashed.wav");
        var header = new byte[44];
        WavFile.WriteCanonicalHeader(header, 400);
        File.WriteAllBytes(path, [.. header, .. Pcm.Constant(1000, 7, 7), 0x01]); // plus half a sample

        Assert.Equal(100, WavFile.Read(path).Frames);
        Assert.Equal(1000, WavFile.Read(path, trustFileLength: true).Frames);
    }

    [Fact]
    public void ReaderFindsDataAfterOtherChunks()
    {
        using var dir = new TempDir();
        string path = dir.File("extensible.wav");
        var bytes = new List<byte>();
        void Add(ReadOnlySpan<byte> b) => bytes.AddRange(b.ToArray());
        void U16(int v) { var b = new byte[2]; BinaryPrimitives.WriteUInt16LittleEndian(b, (ushort)v); bytes.AddRange(b); }
        void U32(uint v) { var b = new byte[4]; BinaryPrimitives.WriteUInt32LittleEndian(b, v); bytes.AddRange(b); }

        Add("RIFF"u8); U32(0); Add("WAVE"u8);
        Add("LIST"u8); U32(3); Add("abc"u8); bytes.Add(0); // odd-sized chunk plus its pad byte
        Add("fmt "u8); U32(40);
        U16(0xFFFE); U16(2); U32(44100); U32(176400); U16(4); U16(16);
        U16(22); U16(16); U32(3); U16(1); Add(new byte[14]); // cbSize, valid bits, channel mask, PCM subformat GUID
        Add("data"u8); U32(8); Add(Pcm.Constant(2, 3, 4));
        File.WriteAllBytes(path, [.. bytes]);

        var info = WavFile.Read(path);
        Assert.True(info.IsCaptureFormat);
        Assert.Equal(2, info.Frames);
        Assert.Equal(bytes.Count - 8, info.DataOffset);
    }
}

public class PacketIndexTests
{
    private static readonly PacketRecord[] Records =
    [
        new(0, 441, PacketFlags.DataDiscontinuity, 0, 10_000_000, 10_100_000, 0),
        new(441, 441, PacketFlags.None, 0, 10_100_000, 10_200_000, 441),
        new(882, 480, PacketFlags.Silent | PacketFlags.TimestampError, 3, 0, 10_300_000, ulong.MaxValue),
    ];

    [Fact]
    public void RecordsRoundTrip()
    {
        using var dir = new TempDir();
        string path = dir.File("chunk.idx");
        using (var writer = new PacketIndexWriter(path, firstSessionFrame: 12345))
        {
            foreach (var record in Records) writer.Append(record);
            Assert.Equal(3, writer.Count);
        }

        Assert.Equal(12345, PacketIndexReader.ReadFirstSessionFrame(path));
        Assert.Equal(Records, PacketIndexReader.ReadAll(path));
        Assert.Equal(PacketIndexFormat.HeaderBytes + 3 * PacketIndexFormat.RecordBytes, new FileInfo(path).Length);
    }

    [Fact]
    public void TornLastRecordIsIgnored()
    {
        using var dir = new TempDir();
        string path = dir.File("chunk.idx");
        using (var writer = new PacketIndexWriter(path, 0))
        {
            writer.Append(Records[0]);
            writer.Append(Records[1]);
        }
        using (var stream = new FileStream(path, FileMode.Append)) stream.Write(new byte[17]);

        Assert.Equal(Records[..2], PacketIndexReader.ReadAll(path));
    }

    [Fact]
    public void ANewIndexHasItsHeaderAtOnce()
    {
        using var dir = new TempDir();
        string path = dir.File("a.idx");
        using var writer = new PacketIndexWriter(path, 12345);
        Assert.Equal(PacketIndexFormat.HeaderBytes, new FileInfo(path).Length);
        Assert.Equal(12345, PacketIndexReader.ReadFirstSessionFrame(path));
    }

    [Fact]
    public void OtherFilesAreRejected()
    {
        using var dir = new TempDir();
        string path = dir.File("not.idx");
        File.WriteAllBytes(path, new byte[64]);
        Assert.Throws<InvalidDataException>(() => PacketIndexReader.ReadAll(path));
    }
}

public class SessionEventLogTests
{
    [Fact]
    public void LinesRoundTripAndATornLastLineIsIgnored()
    {
        using var dir = new TempDir();
        string path = dir.File("events.jsonl");
        using (var log = new SessionEventLog(path))
        {
            log.Write("stream-started", 111, new JsonObject { ["stream"] = 0, ["detail"] = null });
            log.Write("warning", 222);
        }
        File.AppendAllText(path, "{\"t\":333,\"type\":\"err");

        var events = SessionEventLog.ReadAll(path);
        Assert.Equal(2, events.Count);
        Assert.Equal("stream-started", events[0]["type"]!.GetValue<string>());
        Assert.Equal(111, events[0]["t"]!.GetValue<long>());
        Assert.Equal(0, events[0]["stream"]!.GetValue<int>());
        Assert.Equal("warning", events[1]["type"]!.GetValue<string>());
        Assert.NotNull(events[1]["utc"]);
    }
}

public class RecordingReaderTests
{
    /// <summary>Three chunks holding frames 0–99, 100–249 and 250–259, each sample encoding its frame.</summary>
    private static void WriteChunks(string dir)
    {
        long first = 0;
        int number = 1;
        foreach (int frames in new[] { 100, 150, 10 })
        {
            string name = $"chunk-{number++:D4}";
            using (var wav = new PcmWavWriter(Path.Combine(dir, name + ".wav"))) wav.Write(Pcm.Positions(first, frames));
            using (var index = new PacketIndexWriter(Path.Combine(dir, name + ".idx"), first))
                index.Append(new PacketRecord(first, frames, PacketFlags.None, 0, 1_000_000 + first * 227, 0, 0));
            first += frames;
        }
    }

    [Fact]
    public void ReadsAcrossChunkBoundaries()
    {
        using var dir = new TempDir();
        WriteChunks(dir.Path);
        using var reader = RecordingReader.Open(dir.Path);

        Assert.Equal(3, reader.Chunks.Count);
        Assert.Equal(0, reader.FirstFrame);
        Assert.Equal(260, reader.EndFrame);
        Assert.Equal(100, reader.Chunks[1].FirstFrame);

        var buffer = new short[170 * 2];
        Assert.Equal(170, reader.Read(90, buffer));
        for (int i = 0; i < 170; i++)
        {
            Assert.Equal(Pcm.PositionValue(90 + i), buffer[2 * i]);
            Assert.Equal(-Pcm.PositionValue(90 + i), buffer[2 * i + 1]);
        }
    }

    [Fact]
    public void ReadsFewerFramesAtTheEnd()
    {
        using var dir = new TempDir();
        WriteChunks(dir.Path);
        using var reader = RecordingReader.Open(dir.Path);
        var buffer = new short[50 * 2];
        Assert.Equal(5, reader.Read(255, buffer));
        Assert.Equal(0, reader.Read(260, buffer));
    }

    [Fact]
    public void ReadsThePacketsOfEveryChunkInOrder()
    {
        using var dir = new TempDir();
        WriteChunks(dir.Path);
        using var reader = RecordingReader.Open(dir.Path);
        Assert.Equal([0L, 100L, 250L], reader.ReadPackets().Select(p => p.SessionFrame));
    }

    [Fact]
    public void AChunkThatHasNoHeaderYetIsPickedUpLater()
    {
        using var dir = new TempDir();
        WriteChunks(dir.Path);
        using var reader = RecordingReader.Open(dir.Path);

        // The writer has created the next chunk's file, and nothing of it has reached the disk.
        string next = Path.Combine(dir.Path, "chunk-0004.wav");
        File.WriteAllBytes(next, []);
        reader.Refresh();
        Assert.Equal(3, reader.Chunks.Count);
        Assert.Equal(260, reader.EndFrame);

        // Its WAV header has arrived, but its index's hasn't.
        File.Delete(next);
        var writer = new PcmWavWriter(next);
        File.WriteAllBytes(Path.ChangeExtension(next, ".idx"), []);
        reader.Refresh();
        Assert.Equal(3, reader.Chunks.Count);
        writer.Dispose();
        File.Delete(Path.ChangeExtension(next, ".idx"));

        File.Delete(next);
        using (var wav = new PcmWavWriter(next)) wav.Write(Pcm.Positions(260, 40));
        using (var index = new PacketIndexWriter(Path.ChangeExtension(next, ".idx"), 260))
            index.Append(new PacketRecord(260, 40, PacketFlags.None, 0, 2_000_000, 0, 0));
        reader.Refresh();
        Assert.Equal(4, reader.Chunks.Count);
        Assert.Equal(300, reader.EndFrame);
    }

    [Fact]
    public void ASessionsFirstChunkWithoutAHeaderIsNoAudioYet()
    {
        using var dir = new TempDir();
        File.WriteAllBytes(Path.Combine(dir.Path, "chunk-0001.wav"), []);
        using var audio = new SessionAudioSource(dir.Path);
        Assert.Equal(0, audio.EndFrame);
        Assert.Equal(0, audio.Read(0, new short[10]));
    }

    [Fact]
    public void EmptyFolderHasNoAudio()
    {
        using var dir = new TempDir();
        using var reader = RecordingReader.Open(dir.Path);
        Assert.Empty(reader.Chunks);
        Assert.Equal(0, reader.Read(0, new short[10]));
    }
}
