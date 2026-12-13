using System.Collections.Concurrent;
using TrackTap.Core.Capture;
using TrackTap.Core.Recording;
using TrackTap.Core.Storage;

namespace TrackTap.Tests;

public class CaptureWriterTests
{
    private const long Start = 50_000_000;

    private sealed class Harness : IDisposable
    {
        public readonly TempDir Dir = new();
        public readonly SessionEventLog Events;
        public readonly CaptureWriter Writer;
        public readonly ConcurrentQueue<LevelReading> Levels = new();
        public readonly ConcurrentQueue<PacketRecord> Written = new();
        public readonly ConcurrentQueue<TimestampJump> Jumps = new();
        public readonly ConcurrentQueue<string> Failures = new();

        public Harness(long chunkFrames = 1000)
        {
            Events = new SessionEventLog(Dir.File(SessionEventLog.FileName));
            Writer = new CaptureWriter(Dir.Path, chunkFrames, Events);
            Writer.LevelUpdated += Levels.Enqueue;
            Writer.PacketWritten += Written.Enqueue;
            Writer.JumpDetected += Jumps.Enqueue;
            Writer.Failed += Failures.Enqueue;
        }

        public void StartStream(int stream, int pid = 1234) =>
            Writer.OnStreamStarted(new StreamStartInfo(stream, pid, "Test.exe", Start, 441, "test thread"));

        public void StopStream(int stream, long packets, long frames, string reason = "done") =>
            Writer.OnStreamStopped(new StreamStopInfo(stream, StreamStopReason.Requested, reason, Start + 1, packets, frames, 12_000));

        public List<string> EventTypes() =>
            SessionEventLog.ReadAll(Events.Path).Select(e => e["type"]!.GetValue<string>()).ToList();

        public void Dispose()
        {
            Writer.Dispose();
            Events.Dispose();
            Dir.Dispose();
        }
    }

    [Fact]
    public void WritesChunksIndexAndEvents()
    {
        using var h = new Harness(chunkFrames: 1000);
        h.StartStream(0);
        for (int i = 0; i < 10; i++)
            h.Writer.OnPacket(Packets.Make(0, i, Start), Pcm.Positions(i * 441, 441));
        h.StopStream(0, 10, 4410);
        var result = h.Writer.Complete();

        Assert.Null(result.Failure);
        Assert.Equal(4410, result.Frames);
        Assert.Equal(10, result.Packets);
        // A chunk rolls before the first packet that would start past 1000 frames: 3 packets (1323 frames) each.
        Assert.Equal([0L, 1323L, 2646L, 3969L], result.Chunks.Select(c => c.FirstFrame));
        Assert.Equal([1323L, 1323L, 1323L, 441L], result.Chunks.Select(c => c.Frames));
        Assert.Equal("chunk-0002.wav", result.Chunks[1].WavFile);

        var stream = Assert.Single(result.Streams);
        Assert.Equal(1234, stream.ProcessId);
        Assert.Equal(0, stream.FirstFrame);
        Assert.Equal(4410, stream.Frames);
        Assert.Equal(10, stream.Packets);
        Assert.Equal("requested", stream.StopReason);
        Assert.Equal("done", stream.StopDetail);
        Assert.Equal(1.2, stream.MaxWakeIntervalMs);

        using (var reader = RecordingReader.Open(h.Dir.Path))
        {
            Assert.Equal(4410, reader.EndFrame);
            var samples = new short[4410 * 2];
            Assert.Equal(4410, reader.Read(0, samples));
            for (int f = 0; f < 4410; f++) Assert.Equal(Pcm.PositionValue(f), samples[2 * f]);

            var packets = reader.ReadPackets().ToList();
            Assert.Equal(10, packets.Count);
            Assert.Equal(Enumerable.Range(0, 10).Select(i => (long)i * 441), packets.Select(p => p.SessionFrame));
            Assert.Equal(Start + 300_000, packets[3].QpcPositionHns);
        }
        Assert.Equal(h.Written.Select(p => p.SessionFrame), Enumerable.Range(0, 10).Select(i => (long)i * 441));

        var types = h.EventTypes();
        Assert.Equal("stream-started", types[0]);
        Assert.Equal(4, types.Count(t => t == "chunk-opened"));
        Assert.Equal("stream-stopped", types[^1]);
    }

    [Fact]
    public void StreamsShareOneSessionTimeline()
    {
        using var h = new Harness(chunkFrames: 100_000);
        h.StartStream(0, pid: 1);
        h.Writer.OnPacket(Packets.Make(0, 0, Start), Pcm.Constant(441, 1, 1));
        h.StopStream(0, 1, 441);
        h.StartStream(1, pid: 2);
        h.Writer.OnPacket(Packets.Make(1, 0, Start + 90_000_000), Pcm.Constant(441, 2, 2));
        h.Writer.OnPacket(Packets.Make(1, 1, Start + 90_000_000), Pcm.Constant(441, 2, 2));
        h.StopStream(1, 2, 882);
        var result = h.Writer.Complete();

        Assert.Equal(2, result.Streams.Count);
        Assert.Equal(441, result.Streams[1].FirstFrame);
        Assert.Equal(882, result.Streams[1].Frames);
        Assert.Equal(1323, result.Frames);
        Assert.Single(result.Chunks);
        Assert.Equal(0, result.Totals.BenignJumps + result.Totals.AudibleLosses);
    }

    [Fact]
    public void SilentPacketsAreWrittenAsZeros()
    {
        using var h = new Harness();
        h.StartStream(0);
        h.Writer.OnPacket(Packets.Make(0, 0, Start, flags: PacketFlags.Silent), ReadOnlySpan<byte>.Empty);
        var result = h.Writer.Complete();

        Assert.Equal(441, result.Frames);
        Assert.Equal(1, result.Totals.SilentFlagPackets);
        using var reader = RecordingReader.Open(h.Dir.Path);
        var samples = new short[441 * 2];
        Assert.Equal(441, reader.Read(0, samples));
        Assert.All(samples, s => Assert.Equal(0, s));
    }

    [Fact]
    public void LostAudioIsDetectedCountedAndLogged()
    {
        using var h = new Harness();
        h.StartStream(0);
        for (int i = 0; i < 6; i++)
        {
            long late = i >= 3 ? 200_000 : 0; // packets 3–5 come 20 ms late: audio was dropped before packet 3
            h.Writer.OnPacket(Packets.Make(0, i, Start, extraDelayHns: late), Pcm.Constant(441, 8000, -8000));
        }
        var result = h.Writer.Complete();

        Assert.Equal(1, result.Totals.AudibleLosses);
        Assert.Equal(20.0, result.Totals.AudibleLossMs, 6);
        var jump = Assert.Single(h.Jumps);
        Assert.Equal(JumpKind.AudibleLoss, jump.Kind);
        Assert.Equal(3 * 441, jump.SessionFrame);
        Assert.Contains("timestamp-jump", h.EventTypes());
    }

    [Fact]
    public void JumpAtTheTargetsStreamStartIsBenign()
    {
        using var h = new Harness();
        h.StartStream(0);
        h.Writer.OnPacket(Packets.Make(0, 0, Start), Pcm.Constant(441, 0, 1)); // nothing playing yet: dither at most
        h.Writer.OnPacket(Packets.Make(0, 1, Start, extraDelayHns: 124_000), Pcm.Constant(441, 9000, 9000));
        var result = h.Writer.Complete();

        Assert.Equal(1, result.Totals.BenignJumps);
        Assert.Equal(0, result.Totals.AudibleLosses);
    }

    [Fact]
    public void FirstPacketsDiscontinuityFlagIsNotCounted()
    {
        using var h = new Harness();
        h.StartStream(0);
        h.Writer.OnPacket(Packets.Make(0, 0, Start, flags: PacketFlags.DataDiscontinuity), Pcm.Constant(441, 1, 1));
        h.Writer.OnPacket(Packets.Make(0, 1, Start), Pcm.Constant(441, 1, 1));
        h.Writer.OnPacket(Packets.Make(0, 2, Start, flags: PacketFlags.DataDiscontinuity), Pcm.Constant(441, 1, 1));
        var result = h.Writer.Complete();

        Assert.Equal(1, result.Totals.DiscontinuityFlags);
        Assert.Contains("discontinuity-flag", h.EventTypes());
    }

    [Fact]
    public void DeliveryDelayIsMeasured()
    {
        using var h = new Harness();
        h.StartStream(0);
        h.Writer.OnPacket(Packets.Make(0, 0, Start), Pcm.Constant(441, 1, 1)); // 10 ms
        h.Writer.OnPacket(Packets.Make(0, 1, Start) with { ReceivedHns = Start + 100_000 + 300_000 }, Pcm.Constant(441, 1, 1)); // 30 ms
        var result = h.Writer.Complete();

        Assert.Equal(10.0, result.Totals.DeliveryDelayMinMs, 6);
        Assert.Equal(20.0, result.Totals.DeliveryDelayMeanMs, 6);
        Assert.Equal(30.0, result.Totals.DeliveryDelayMaxMs, 6);
        Assert.Equal(1, result.Totals.LatePackets);
    }

    [Fact]
    public void LevelsArePublishedForEvery50Milliseconds()
    {
        using var h = new Harness();
        h.StartStream(0);
        for (int i = 0; i < 10; i++)
        {
            short value = (short)(i < 5 ? 1000 : 16384);
            h.Writer.OnPacket(Packets.Make(0, i, Start), Pcm.Constant(441, value, (short)-value));
        }
        h.Writer.Complete();

        var levels = h.Levels.ToList();
        Assert.Equal(2, levels.Count);
        Assert.Equal(1000 / 32768f, levels[0].PeakLeft, 6);
        Assert.Equal(0.5f, levels[1].PeakRight, 6);
        Assert.Equal(0.5f, levels[1].RmsLeft, 6);
    }

    [Fact]
    public void TakePeakReportsTheLoudestSampleSinceTheLastCall()
    {
        using var h = new Harness();
        Assert.Null(h.Writer.TakePeak());
        h.StartStream(0);
        h.Writer.OnPacket(Packets.Make(0, 0, Start), Pcm.Constant(441, 300, -700));
        h.Writer.OnPacket(Packets.Make(0, 1, Start), Pcm.Constant(441, 5, 5));
        Wait.Until(() => h.Writer.Snapshot().Packets == 2);

        Assert.Equal(700, h.Writer.TakePeak());
        Assert.Null(h.Writer.TakePeak());
    }

    [Fact]
    public void PacketsAfterCompleteAreDropped()
    {
        using var h = new Harness();
        h.Writer.Complete();
        h.Writer.OnPacket(Packets.Make(0, 0, Start), Pcm.Constant(441, 1, 1));
        h.Writer.Note("late");
        Assert.Equal(0, h.Writer.Complete().Packets);
    }

    [Fact]
    public void WriteFailureStopsWritingAndIsReported()
    {
        using var h = new Harness();
        // A folder where the first chunk file should go makes creating it fail, as a full disk would.
        Directory.CreateDirectory(h.Dir.File("chunk-0001.wav"));
        h.StartStream(0);
        h.Writer.OnPacket(Packets.Make(0, 0, Start), Pcm.Constant(441, 1, 1));
        h.Writer.OnPacket(Packets.Make(0, 1, Start), Pcm.Constant(441, 1, 1));
        var result = h.Writer.Complete();

        Assert.NotNull(result.Failure);
        Assert.Equal(result.Failure, h.Writer.Failure);
        Assert.Single(h.Failures);
        Assert.Equal(0, result.Packets);
        Assert.Contains("error", h.EventTypes());
    }

    [Fact]
    public void AThrowingHandlerDoesNotStopTheWriter()
    {
        using var h = new Harness();
        h.Writer.PacketWritten += _ => throw new InvalidOperationException("bad handler");
        h.StartStream(0);
        for (int i = 0; i < 3; i++) h.Writer.OnPacket(Packets.Make(0, i, Start), Pcm.Constant(441, 1, 1));
        var result = h.Writer.Complete();

        Assert.Null(result.Failure);
        Assert.Equal(3, result.Packets);
        Assert.Equal(3, h.Written.Count);
    }
}
