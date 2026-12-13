using TrackTap.Core.Capture;
using TrackTap.Core.Monitoring;
using TrackTap.Core.Segmenting;
using TrackTap.Core.Storage;

namespace TrackTap.Tests;

/// <summary>A synthetic recording: audio built from tones and silence, with 10 ms packets stamped without gaps.</summary>
internal sealed class Recording
{
    public const long T0 = 50_000_000_000;
    public const int Rate = CaptureFormat.SampleRate;
    private readonly List<short> _samples = [];

    public long Frames => _samples.Count / 2;

    public static long Hns(double seconds) => T0 + (long)Math.Round(seconds * 1e7);

    public static long Frame(double seconds) => (long)Math.Round(seconds * Rate);

    public Recording Tone(double seconds, double hz, double amplitude = 0.25)
    {
        long n = Frame(seconds);
        for (long i = 0; i < n; i++)
        {
            short s = (short)Math.Round(amplitude * 32767 * Math.Sin(2 * Math.PI * hz * i / Rate));
            _samples.Add(s);
            _samples.Add(s);
        }
        return this;
    }

    public Recording Silence(double seconds) => Level(seconds, 0);

    /// <summary>Windows' ±1 LSB dither, as during a pause.</summary>
    public Recording Dither(double seconds) => Level(seconds, 1);

    /// <summary>Low-level content whose samples alternate ±peak.</summary>
    public Recording Level(double seconds, int peak)
    {
        long n = Frame(seconds);
        for (long i = 0; i < n; i++)
        {
            short s = (short)(i % 2 == 0 ? peak : -peak);
            _samples.Add(s);
            _samples.Add(s);
        }
        return this;
    }

    public MemoryAudioSource Audio() => new([.. _samples]);

    public IEnumerable<PacketRecord> Packets()
    {
        for (long f = 0; f < Frames; f += 441)
        {
            int frames = (int)Math.Min(441, Frames - f);
            long qpc = T0 + CaptureFormat.FramesToHns(f);
            yield return new PacketRecord(f, frames, PacketFlags.None, 0, qpc, qpc + 100_000, (ulong)f);
        }
    }
}

public class SegmenterTests
{
    private const long Ms2 = 88; // 2 ms in frames

    private static TrackInfo Info(string title) => TrackInfo.From(title, "Test Artist — Test Album", "");

    private static TrackEvent Start(double s, string title) =>
        new(Recording.Hns(s), TrackEventKind.TrackStarted) { Track = Info(title) };

    private static TrackEvent Duration(double s, double seconds) =>
        new(Recording.Hns(s), TrackEventKind.DurationKnown) { Duration = seconds };

    private static TrackEvent Event(double s, TrackEventKind kind) => new(Recording.Hns(s), kind);

    private static TrackEvent Position(double s, double position) =>
        new(Recording.Hns(s), TrackEventKind.Position) { Position = position };

    private static (List<Segment> Segments, List<string> Notes) Cut(
        Recording r, IEnumerable<TrackEvent> events, IEnumerable<long>? losses = null, Func<PacketRecord, PacketRecord>? map = null)
    {
        var segmenter = new Segmenter(r.Audio());
        foreach (var p in r.Packets()) segmenter.AddPacket(map?.Invoke(p) ?? p);
        foreach (long loss in losses ?? []) segmenter.AddLoss(loss);
        segmenter.AddRange(events);
        segmenter.Advance();
        segmenter.Finish();
        return (segmenter.TakeFinished(), segmenter.TakeNotes());
    }

    private static void Near(long expected, long actual, long tolerance = Ms2) =>
        Assert.InRange(actual, expected - tolerance, expected + tolerance);

    [Fact]
    public void GaplessChangesAreCutAtTheBoundary()
    {
        var r = new Recording().Silence(1).Tone(10, 440).Tone(10, 660).Silence(1);
        // The media controls' event comes about 5 ms before the audio boundary.
        var (segments, _) = Cut(r, [Start(0.995, "A"), Duration(1.1, 10), Start(10.995, "B"), Duration(11.1, 10), Event(20.995, TrackEventKind.NothingPlaying)]);

        Assert.Equal(2, segments.Count);
        Near(Recording.Frame(1), segments[0].FirstFrame);
        Near(Recording.Frame(11), segments[0].LastFrame);
        Near(Recording.Frame(11), segments[1].FirstFrame);
        Near(Recording.Frame(21), segments[1].LastFrame);
        Assert.All(segments, s => Assert.Equal(SegmentStatus.Complete, s.Status));
        Assert.Equal(["A", "B"], segments.Select(s => s.Track!.Title));
    }

    [Fact]
    public void ALateEventSnapsToTheNextSongsLoudOnset()
    {
        // Real songs: the next song's first sound came up to 30 ms before the event, sometimes loud.
        var r = new Recording().Silence(1).Tone(5, 440).Silence(0.5).Tone(5, 660).Silence(1);
        var (segments, _) = Cut(r, [Start(0.995, "A"), Duration(1.1, 5.5), Start(6.52 - 0.005, "B"), Duration(6.6, 5), Event(11.495, TrackEventKind.NothingPlaying)]);

        Near(Recording.Frame(6.5), segments[0].LastFrame);
        Near(Recording.Frame(6.5), segments[1].FirstFrame);
        Assert.All(segments, s => Assert.Equal(SegmentStatus.Complete, s.Status));
    }

    [Fact]
    public void AnEarlyEventAtARealGapKeepsTheOldSongsTail()
    {
        // As measured: the event came about 12 ms before the old track's last sound, then a 139 ms gap.
        var r = new Recording().Silence(1).Tone(5, 1000).Silence(0.139).Tone(5, 550).Silence(1);
        var (segments, _) = Cut(r, [Start(0.995, "A"), Duration(1.1, 5), Start(6.0 - 0.012 - 0.005, "B"), Duration(6.1, 5), Event(11.134, TrackEventKind.NothingPlaying)]);

        Near(Recording.Frame(6.0), segments[0].LastFrame, tolerance: 44);
        Near(Recording.Frame(6.139), segments[1].FirstFrame);
        Assert.All(segments, s => Assert.Equal(SegmentStatus.Complete, s.Status));
    }

    [Fact]
    public void LeadingDigitalSilenceIsTrimmed()
    {
        // Pressing play: the event came 111 ms before the audio.
        var r = new Recording().Silence(1).Tone(10, 440).Silence(1);
        var (segments, _) = Cut(r, [Start(0.889, "A"), Duration(1, 10), Event(10.995, TrackEventKind.NothingPlaying)]);

        Near(Recording.Frame(1), Assert.Single(segments).FirstFrame);
    }

    [Fact]
    public void NearSilenceWhileATrackLoadsIsTrimmed()
    {
        // While a player loads a track it can play seconds at about −73 dBFS (7 LSB) before the music (3.2 s seen).
        var r = new Recording().Silence(1).Level(3.2, 7).Tone(10, 440).Silence(1);
        var (segments, _) = Cut(r, [Start(0.995, "A"), Duration(1.1, 10), Event(14.195, TrackEventKind.NothingPlaying)]);

        var song = Assert.Single(segments);
        Near(Recording.Frame(4.2), song.FirstFrame);
        Assert.Equal(SegmentStatus.Complete, song.Status);
    }

    [Fact]
    public void AQuietIntroAboveMinus60DbfsIsKept()
    {
        var r = new Recording().Silence(1).Level(0.5, 100).Tone(10, 440).Silence(1); // about −50 dBFS
        var (segments, _) = Cut(r, [Start(0.995, "A"), Duration(1.1, 10.5), Event(11.495, TrackEventKind.NothingPlaying)]);

        Near(Recording.Frame(1), Assert.Single(segments).FirstFrame);
    }

    [Fact]
    public void APauseIsCutOutAndTheSongIsAltered()
    {
        // The audio stops about 30 ms after Paused and returns about 90 ms after Playing (as measured).
        var r = new Recording().Silence(1).Tone(8, 440).Dither(10).Tone(12, 440).Silence(1);
        var (segments, _) = Cut(r, [Start(0.995, "A"), Duration(1.1, 20), Event(8.97, TrackEventKind.Paused), Event(18.91, TrackEventKind.Resumed), Event(30.995, TrackEventKind.NothingPlaying)]);

        var song = Assert.Single(segments);
        Assert.Equal(2, song.Parts.Count);
        Near(Recording.Frame(9), song.Parts[0].End, tolerance: 44);
        Near(Recording.Frame(19), song.Parts[1].Start);
        Assert.Equal(SegmentStatus.Altered, song.Status);
        Assert.Equal(SegmentIssues.Paused, song.Issues);
        Assert.InRange(song.Seconds, 19.9, 20.1);
    }

    [Fact]
    public void ASongLoadedButPausedUntilLaterStartsAtTheResume()
    {
        var r = new Recording().Silence(1).Dither(5).Tone(10, 440).Silence(1);
        var (segments, _) = Cut(r, [Event(0.5, TrackEventKind.Paused), Start(0.995, "A"), Duration(1.1, 10), Event(5.91, TrackEventKind.Resumed), Event(15.995, TrackEventKind.NothingPlaying)]);

        var song = Assert.Single(segments);
        Assert.Single(song.Parts);
        Near(Recording.Frame(6), song.FirstFrame);
        Assert.Equal(SegmentStatus.Complete, song.Status);
    }

    [Fact]
    public void ASkippedSongIsShorterSoIncomplete()
    {
        var r = new Recording().Silence(1).Tone(10, 440).Silence(0.1).Tone(10, 660).Silence(1);
        var (segments, _) = Cut(r, [Start(0.995, "A"), Duration(1.1, 200), Start(10.995, "B"), Duration(11.2, 10), Event(21.095, TrackEventKind.NothingPlaying)]);

        Assert.Equal(SegmentStatus.Incomplete, segments[0].Status);
        Assert.Equal(SegmentIssues.Shorter, segments[0].Issues);
        Assert.Equal(SegmentStatus.Complete, segments[1].Status);
    }

    [Fact]
    public void ASeekMakesItIncomplete()
    {
        var r = new Recording().Silence(1).Tone(20, 440).Silence(1);
        var (segments, _) = Cut(r, [Start(0.995, "A"), Duration(1.1, 20), Position(2, 1), Position(3, 2), Position(4, 13), Event(20.995, TrackEventKind.NothingPlaying)]);

        Assert.True(Assert.Single(segments).Issues.HasFlag(SegmentIssues.Seeked));
        Assert.Equal(SegmentStatus.Incomplete, segments[0].Status);
    }

    [Fact]
    public void ASeekBackMakesItIncomplete()
    {
        var r = new Recording().Silence(1).Tone(20, 440).Silence(1);
        var (segments, _) = Cut(r, [Start(0.995, "A"), Duration(1.1, 20), Position(5, 4), Position(6, 1), Event(20.995, TrackEventKind.NothingPlaying)]);

        Assert.True(Assert.Single(segments).Issues.HasFlag(SegmentIssues.Seeked));
    }

    [Fact]
    public void APositionThatFallsBehindIsNotASeek()
    {
        // The reported position stood still for 2–3 s after a resume while the audio played on; only the length decides.
        var r = new Recording().Silence(1).Tone(20, 440).Silence(1);
        var (segments, _) = Cut(r, [Start(0.995, "A"), Duration(1.1, 20), Position(2, 1), Position(5, 1), Position(6, 2), Event(20.995, TrackEventKind.NothingPlaying)]);

        var song = Assert.Single(segments);
        Assert.Equal(SegmentIssues.None, song.Issues);
        Assert.Equal(SegmentStatus.Complete, song.Status);
    }

    [Fact]
    public void DraggingTheProgressBarWhilePausedIsASeek()
    {
        // Some players pause while the progress bar is dragged, and the position jumps about.
        var r = new Recording().Silence(1).Tone(10, 440).Dither(1).Tone(10, 440).Silence(1);
        var paused = new TrackEvent(Recording.Hns(11.05), TrackEventKind.Position) { Position = 10, Playing = false };
        var dragged = new TrackEvent(Recording.Hns(11.2), TrackEventKind.Position) { Position = 19, Playing = false };
        var (segments, _) = Cut(r, [Start(0.995, "A"), Duration(1.1, 30), Event(10.97, TrackEventKind.Paused), paused, dragged, Event(11.91, TrackEventKind.Resumed), Event(21.995, TrackEventKind.NothingPlaying)]);

        Assert.True(Assert.Single(segments).Issues.HasFlag(SegmentIssues.Seeked));
    }

    [Fact]
    public void PositionsThatKeepUpWithTheClockAreNoSeek()
    {
        var r = new Recording().Silence(1).Tone(20, 440).Silence(1);
        // Whole seconds, refreshed about every 1.02 s, sometimes skipping one (as measured).
        var (segments, _) = Cut(r, [Start(0.995, "A"), Duration(1.1, 20), Position(1.001, 0), Position(2.07, 0), Position(3.09, 1), Position(4.11, 3), Position(5.13, 4), Event(20.995, TrackEventKind.NothingPlaying)]);

        Assert.Equal(SegmentStatus.Complete, Assert.Single(segments).Status);
    }

    [Fact]
    public void RepeatOneGivesOneSongPerLoop()
    {
        var r = new Recording().Silence(1).Tone(10, 440).Tone(10, 440).Silence(1);
        var restart = Start(10.995, "A") with { IsRestart = true };
        var (segments, _) = Cut(r, [Start(0.995, "A"), Duration(1.1, 10), restart, Duration(11.1, 10), Event(20.995, TrackEventKind.NothingPlaying)]);

        Assert.Equal(2, segments.Count);
        Assert.All(segments, s => Assert.Equal(SegmentStatus.Complete, s.Status));
        Near(Recording.Frame(11), segments[1].FirstFrame);
    }

    [Fact]
    public void LostAudioInsideASongMakesItIncomplete()
    {
        var r = new Recording().Silence(1).Tone(10, 440).Silence(1);
        var (segments, _) = Cut(r, [Start(0.995, "A"), Duration(1.1, 10), Event(10.995, TrackEventKind.NothingPlaying)], losses: [Recording.Frame(5)]);

        Assert.Equal(SegmentIssues.LostAudio, Assert.Single(segments).Issues);
    }

    [Fact]
    public void ACaptureRestartInsideASongMakesItIncomplete()
    {
        var r = new Recording().Silence(1).Tone(10, 440).Silence(1);
        var (segments, _) = Cut(r, [Start(0.995, "A"), Duration(1.1, 10), Event(10.995, TrackEventKind.NothingPlaying)],
            map: p => p.SessionFrame >= Recording.Frame(6) ? p with { Stream = 1 } : p);

        Assert.True(Assert.Single(segments).Issues.HasFlag(SegmentIssues.CaptureInterrupted));
    }

    [Fact]
    public void StoppingTheRecordingMidSongMarksIt()
    {
        var r = new Recording().Silence(1).Tone(10, 440);
        var (segments, _) = Cut(r, [Start(0.995, "A"), Duration(1.1, 200)]);

        Assert.Equal(SegmentIssues.StoppedMidSong | SegmentIssues.Shorter, Assert.Single(segments).Issues);
    }

    [Theory]
    [InlineData(50.0)]
    [InlineData(0.4)] // the position says nearly the start, but sound was already playing when the recording began
    public void ASongAlreadyPlayingWhenTheRecordingBeganJoinedMidSong(double position)
    {
        var r = new Recording().Tone(10, 440).Silence(1);
        var initial = Start(0.2, "A") with { IsInitial = true, Playing = true, Position = position };
        var (segments, _) = Cut(r, [initial, Duration(0.3, 60), Event(9.995, TrackEventKind.NothingPlaying)]);

        var song = Assert.Single(segments);
        Assert.Equal("A", song.Track!.Title);
        Assert.Equal(0, song.StartFrame);
        Assert.True(song.Issues.HasFlag(SegmentIssues.JoinedMidSong));
    }

    [Fact]
    public void SilentAndShortSegmentsAreDropped()
    {
        // A track that was loaded but never played, and the silent stretch after the queue ends.
        var r = new Recording().Silence(5).Tone(10, 440).Silence(3);
        var (segments, notes) = Cut(r, [Start(0.5, "Never Played"), Start(4.995, "B"), Duration(5.1, 10), Event(14.995, TrackEventKind.NothingPlaying)]);

        Assert.Equal("B", Assert.Single(segments).Track!.Title);
        Assert.Contains(notes, n => n.Contains("Never Played"));
    }

    [Fact]
    public void EventsWaitForTwoSecondsOfAudioAfterThem()
    {
        var r = new Recording().Silence(1).Tone(20, 440).Silence(1);
        var segmenter = new Segmenter(r.Audio());
        var packets = r.Packets().ToList();
        segmenter.Add(Start(0.995, "A"));
        segmenter.Add(Start(10.995, "B"));

        foreach (var p in packets.Where(p => p.SessionFrame < Recording.Frame(12.9))) segmenter.AddPacket(p);
        segmenter.Advance();
        Assert.Equal(1, segmenter.PendingCount);
        Assert.Empty(segmenter.TakeFinished());

        foreach (var p in packets.Where(p => p.SessionFrame >= Recording.Frame(12.9))) segmenter.AddPacket(p);
        segmenter.Advance();
        Assert.Equal(0, segmenter.PendingCount);
        Assert.Equal("A", Assert.Single(segmenter.TakeFinished()).Track!.Title);
    }

    // Sound that no track covers (docs/architecture.md, "Sound without track names").

    [Fact]
    public void SoundWithoutATrackBecomesUntitledRecordings()
    {
        var r = new Recording().Silence(2).Tone(8, 440).Silence(15).Tone(6, 660).Silence(3);
        var (segments, _) = Cut(r, []);

        Assert.Equal(2, segments.Count);
        Assert.All(segments, s => Assert.Null(s.Track));
        Assert.All(segments, s => Assert.Equal(SegmentStatus.Untitled, s.Status));
        Assert.All(segments, s => Assert.Equal(SegmentIssues.None, s.Issues));
        // Each starts 0.1 s before its first sound and ends 0.2 s after its last, to the 20 ms the scan sees.
        Near(Recording.Frame(1.9), segments[0].FirstFrame, tolerance: 882);
        Near(Recording.Frame(10.2), segments[0].LastFrame, tolerance: 882);
        Near(Recording.Frame(24.9), segments[1].FirstFrame, tolerance: 882);
        Near(Recording.Frame(31.2), segments[1].LastFrame, tolerance: 882);
        Assert.Equal([1, 2], segments.Select(s => s.Number));
        // It is dated by its first sound.
        Assert.InRange(segments[1].StartHns, Recording.Hns(24.85), Recording.Hns(24.95));
    }

    [Fact]
    public void AShortSilenceDoesNotSplitAnUntitledRecording()
    {
        var r = new Recording().Tone(6, 440).Silence(5).Tone(6, 440).Silence(1);
        var (segments, _) = Cut(r, []);

        var recording = Assert.Single(segments);
        Assert.Equal(0, recording.FirstFrame);
        Assert.InRange(recording.Seconds, 17.1, 17.3);
    }

    [Fact]
    public void ShortSoundsWithoutATrackAreDropped()
    {
        // A notification sound, then something worth keeping.
        var r = new Recording().Silence(2).Tone(2, 880).Silence(12).Tone(8, 440).Silence(1);
        var (segments, notes) = Cut(r, []);

        Near(Recording.Frame(15.9), Assert.Single(segments).FirstFrame, tolerance: 882);
        Assert.Contains(notes, n => n.Contains("without a track name"));
    }

    [Fact]
    public void SoundBeforeATrackAndAfterTheLastOneIsKeptUntitled()
    {
        var r = new Recording().Silence(1).Tone(7, 300).Tone(10, 440).Silence(1).Tone(6, 300).Silence(1);
        var (segments, _) = Cut(r, [Start(7.995, "A"), Duration(8.1, 10), Event(17.995, TrackEventKind.NothingPlaying)]);

        Assert.Equal([SegmentStatus.Untitled, SegmentStatus.Complete, SegmentStatus.Untitled], segments.Select(s => s.Status));
        Assert.Equal([1, 2, 3], segments.Select(s => s.Number));
        // The untitled sound runs up to the track's cut, and no further.
        Near(Recording.Frame(8), segments[0].LastFrame);
        Near(Recording.Frame(8), segments[1].FirstFrame);
        Assert.Equal("A", segments[1].Track!.Title);
        Near(Recording.Frame(18.9), segments[2].FirstFrame, tolerance: 882);
    }

    [Fact]
    public void ATrackLoadedLongAfterTheStartIsCutAndNotUsedToNameWhatCameBefore()
    {
        // The player opens 9 s into the recording, and its media session says what it is starting to play.
        var r = new Recording().Tone(8, 300).Silence(1).Tone(10, 440).Silence(1);
        var late = Start(8.995, "A") with { IsInitial = true, Playing = true, Position = 0 };
        var (segments, _) = Cut(r, [late, Duration(9.1, 10), Event(18.995, TrackEventKind.NothingPlaying)]);

        Assert.Equal(2, segments.Count);
        Assert.Equal(SegmentStatus.Untitled, segments[0].Status);
        Assert.InRange(segments[0].Seconds, 8.0, 8.3);
        Assert.Equal("A", segments[1].Track!.Title);
        Assert.Equal(SegmentStatus.Complete, segments[1].Status);
        Near(Recording.Frame(9), segments[1].FirstFrame);
    }

    [Fact]
    public void LostAudioInAnUntitledRecordingIsMarked()
    {
        var r = new Recording().Silence(1).Tone(10, 440).Silence(1);
        var (segments, _) = Cut(r, [], losses: [Recording.Frame(5)]);

        var recording = Assert.Single(segments);
        Assert.Equal(SegmentStatus.Untitled, recording.Status);
        Assert.Equal(SegmentIssues.LostAudio, recording.Issues);
    }

    [Fact]
    public void AnUntitledRecordingIsFinishedOnceItHasBeenSilentForTenSeconds()
    {
        var r = new Recording().Silence(1).Tone(8, 440).Silence(14).Tone(6, 440).Silence(1);
        var segmenter = new Segmenter(r.Audio());
        var packets = r.Packets().ToList();

        // 19 s in: the sound ended 10 s ago, but the scan stays 2 s behind the audio.
        foreach (var p in packets.Where(p => p.SessionFrame < Recording.Frame(19))) segmenter.AddPacket(p);
        segmenter.Advance();
        Assert.Empty(segmenter.TakeFinished());

        foreach (var p in packets.Where(p => p.SessionFrame >= Recording.Frame(19) && p.SessionFrame < Recording.Frame(21.5))) segmenter.AddPacket(p);
        segmenter.Advance();
        var first = Assert.Single(segmenter.TakeFinished());
        Assert.Equal(SegmentStatus.Untitled, first.Status);
        Assert.InRange(first.Seconds, 8.2, 8.4);

        foreach (var p in packets.Where(p => p.SessionFrame >= Recording.Frame(21.5))) segmenter.AddPacket(p);
        segmenter.Advance();
        segmenter.Finish();
        Assert.Equal(2, Assert.Single(segmenter.TakeFinished()).Number);
    }

    [Fact]
    public void CuttingLiveAndCuttingAfterwardsGiveTheSameSegments()
    {
        var r = new Recording().Silence(1).Tone(7, 300).Silence(11).Tone(3, 880).Silence(11).Tone(10, 440).Tone(10, 660).Silence(12).Tone(6, 300).Silence(2);
        TrackEvent[] events = [Start(32.995, "A"), Duration(33.1, 10), Start(42.995, "B"), Duration(43.1, 10), Event(52.995, TrackEventKind.NothingPlaying)];
        var (afterwards, _) = Cut(r, events);

        // Live: packets arrive as time passes, events half a second late, and Advance runs ten times a second.
        var segmenter = new Segmenter(r.Audio());
        var live = new List<Segment>();
        var pending = new Queue<TrackEvent>(events);
        int n = 0;
        foreach (var p in r.Packets())
        {
            segmenter.AddPacket(p);
            while (pending.Count > 0 && pending.Peek().Hns + 5_000_000 <= p.QpcPositionHns) segmenter.Add(pending.Dequeue());
            if (++n % 10 == 0)
            {
                segmenter.Advance();
                live.AddRange(segmenter.TakeFinished());
            }
        }
        segmenter.Finish();
        live.AddRange(segmenter.TakeFinished());

        Assert.Equal(
            afterwards.Select(s => (s.Number, s.Track?.Title, s.Status, s.FirstFrame, s.LastFrame)),
            live.Select(s => (s.Number, s.Track?.Title, s.Status, s.FirstFrame, s.LastFrame)));
        Assert.Equal([SegmentStatus.Untitled, SegmentStatus.Complete, SegmentStatus.Complete, SegmentStatus.Untitled], afterwards.Select(s => s.Status));
    }
}
