using TrackTap.Core.Monitoring;
using TrackTap.Core.Segmenting;

namespace TrackTap.Tests;

/// <summary>Event sequences shaped like the ones recorded from a real player's media session.</summary>
public class TrackInterpreterTests
{
    private const long T0 = 900_000_000_000;
    private const string LineA = "TrackTap Test Signals — TrackTap Test Album";

    private static long At(double seconds) => T0 + (long)(seconds * 1e7);

    private static MonitorEvent Media(double s, string title, string artist = LineA, bool initial = false) =>
        new(At(s), MonitorEventKind.SmtcMedia) { Title = title, Artist = artist, IsInitial = initial };

    private static MonitorEvent Timeline(double s, double position, double duration, bool playing = true) =>
        new(At(s), MonitorEventKind.SmtcTimeline) { Position = position, Duration = duration, State = playing ? PlaybackState.Playing : PlaybackState.Paused };

    private static MonitorEvent Playback(double s, PlaybackState state, bool initial = false) =>
        new(At(s), MonitorEventKind.SmtcPlayback) { State = state, IsInitial = initial };

    private static List<TrackEvent> Run(params MonitorEvent[] events)
    {
        var interpreter = new TrackInterpreter();
        var result = new List<TrackEvent>();
        foreach (var e in events)
        {
            interpreter.Add(e);
            result.AddRange(interpreter.Take());
        }
        interpreter.Advance(long.MaxValue);
        result.AddRange(interpreter.Take());
        return result;
    }

    private static List<TrackEvent> Starts(List<TrackEvent> events) => events.Where(e => e.Kind == TrackEventKind.TrackStarted).ToList();

    [Fact]
    public void ATrackChangeIsReportedOnceDespiteTheDuplicateEvent()
    {
        var events = Run(
            new MonitorEvent(At(0), MonitorEventKind.SmtcSession) { SessionPresent = true },
            Playback(0, PlaybackState.Playing, initial: true),
            Timeline(0, 12.0, 30, playing: true) with { IsInitial = true },
            Media(0, "Tone A", initial: true),
            Media(18, "Tone B"),
            Media(18.0001, "Tone B"),
            Timeline(18.002, 0, 0),
            Timeline(18.1, 0, 30));

        var starts = Starts(events);
        Assert.Equal(2, starts.Count);
        Assert.True(starts[0].IsInitial);
        Assert.Equal(12.0, starts[0].Position);
        Assert.True(starts[0].Playing);
        Assert.Equal("Tone B", starts[1].Track!.Title);
        Assert.Equal(At(18), starts[1].Hns);
        Assert.False(starts[1].IsRestart);
        Assert.Contains(events, e => e is { Kind: TrackEventKind.DurationKnown, Duration: 30 });
    }

    [Fact]
    public void RepeatOneIsARestart()
    {
        // As measured: one same-properties event per loop, then the timeline reset with the duration unknown.
        var events = Run(
            Media(0, "Tone C", initial: true),
            Timeline(0.1, 0, 30),
            Timeline(28.9, 28, 30),
            Media(30, "Tone C"),
            Timeline(30.001, 0.0015, 0),
            Timeline(30.09, 0.0013, 30));

        var restart = Assert.Single(Starts(events), e => e.IsRestart);
        Assert.Equal(At(30), restart.Hns);
        Assert.Equal("Tone C", restart.Track!.Title);
    }

    [Fact]
    public void TheSamePropertiesMidSongWithoutATimelineResetAreNotARestart()
    {
        var events = Run(
            Media(0, "Song", initial: true),
            Timeline(0.1, 0, 200),
            Timeline(60, 60, 200),
            Media(61, "Song"),            // a metadata refresh, say
            Timeline(61.5, 61, 200),
            Timeline(62.5, 62, 200));

        Assert.DoesNotContain(events, e => e.IsRestart);
    }

    [Fact]
    public void TheSamePropertiesJustAfterAChangeAreNotARestart()
    {
        // At 1.2 s into a song the position is still 0, which mustn't be taken for a reset.
        var events = Run(
            Media(0, "Song", initial: true),
            Timeline(0.1, 0, 200),
            Media(1.2, "Song"),
            Timeline(1.21, 0.0015, 200));

        Assert.DoesNotContain(events, e => e.IsRestart);
    }

    [Fact]
    public void AnEntryWithoutATitleAndALostSessionMeanNothingIsPlaying()
    {
        var events = Run(
            Media(0, "Tone A", initial: true),
            Media(22, "", artist: ""),
            Playback(22.001, PlaybackState.Paused),
            Media(30, "Tone B"),
            new MonitorEvent(At(40), MonitorEventKind.SmtcSession) { SessionPresent = false });

        Assert.Equal(
            [TrackEventKind.TrackStarted, TrackEventKind.NothingPlaying, TrackEventKind.Paused, TrackEventKind.TrackStarted, TrackEventKind.NothingPlaying],
            events.Select(e => e.Kind));
    }

    [Fact]
    public void PauseAndResumeAreReportedButNotTheInitialState()
    {
        var events = Run(
            Playback(0, PlaybackState.Playing, initial: true),
            Media(0, "Song", initial: true),
            Playback(52, PlaybackState.Paused),
            Playback(52.0001, PlaybackState.Paused),
            Playback(67.6, PlaybackState.Playing));

        Assert.Equal(
            [TrackEventKind.TrackStarted, TrackEventKind.Paused, TrackEventKind.Resumed],
            events.Select(e => e.Kind));
    }

    [Fact]
    public void PositionsSayWhetherThePlayerWasPlaying()
    {
        // Paused positions matter: in some players, dragging the progress bar pauses while the position jumps.
        var events = Run(
            Media(0, "Song", initial: true),
            Timeline(1, 1, 200, playing: true),
            Timeline(2, 2, 200, playing: false));

        Assert.Equal([true, false], events.Where(e => e.Kind == TrackEventKind.Position).Select(e => e.Playing ?? true));
    }

    [Fact]
    public void ATitleWithoutAnArtistStartsATrack()
    {
        // A web video, a radio station, or a player's "not playing" entry: all have a title and no artist.
        var events = Run(
            Media(0, "Tone A", initial: true),
            Media(22, "Not Playing", artist: ""),
            Media(30, "Tone B"));

        Assert.Equal(["Tone A", "Not Playing", "Tone B"], Starts(events).Select(e => e.Track!.Title));
        Assert.DoesNotContain(events, e => e.Kind == TrackEventKind.NothingPlaying);
    }

    [Fact]
    public void PropertiesThatCouldNotBeReadChangeNothing()
    {
        var events = Run(
            Media(0, "Tone A", initial: true),
            new MonitorEvent(At(5), MonitorEventKind.SmtcMedia) { Detail = "error: the session went away" },
            Media(22, "Tone B"));

        Assert.Equal([TrackEventKind.TrackStarted, TrackEventKind.TrackStarted], events.Select(e => e.Kind));
    }

    [Fact]
    public void SwitchingToAnotherSessionStartsItsTrack()
    {
        // The source attaches to a different media session without the old one going away first.
        var events = Run(
            Media(0, "Tone A", initial: true),
            new MonitorEvent(At(40), MonitorEventKind.SmtcSession) { SessionPresent = true },
            Media(40, "Tone B", initial: true));

        var starts = Starts(events);
        Assert.Equal(2, starts.Count);
        Assert.True(starts[1].IsInitial);
        Assert.Equal("Tone B", starts[1].Track!.Title);
    }
}
