using TrackTap.Core.Monitoring;

namespace TrackTap.Core.Segmenting;

public enum TrackEventKind
{
    /// <summary>A track started (or the same one started again). The segmenter cuts here.</summary>
    TrackStarted,

    /// <summary>Nothing is loaded any more: the app's media session went away, or reports no title. The segmenter cuts here.</summary>
    NothingPlaying,

    Paused,
    Resumed,

    /// <summary>The current track's duration became known.</summary>
    DurationKnown,

    /// <summary>The playback position (seconds) at <see cref="TrackEvent.Hns"/>, for spotting seeks.</summary>
    Position,
}

/// <summary>A song-level event, interpreted from the media controls' observations.</summary>
public sealed record TrackEvent(long Hns, TrackEventKind Kind)
{
    public TrackInfo? Track { get; init; }

    /// <summary>The same track started again: Repeat One, or the same song twice in a row.</summary>
    public bool IsRestart { get; init; }

    /// <summary>The track that was already loaded when monitoring began; not a change.</summary>
    public bool IsInitial { get; init; }

    /// <summary>For an initial track: whether it was playing then.</summary>
    public bool? Playing { get; init; }

    public double? Position { get; init; }

    public double? Duration { get; init; }
}

/// <summary>
/// Turns the media controls' observations into song-level events (docs/architecture.md, "Interpreting the events").
/// Feed events in time order with <see cref="Add"/>; call <see cref="Advance"/> as time passes, because a restart is
/// only confirmed by a timeline reset up to 0.5 s after its properties event.
/// </summary>
public sealed class TrackInterpreter
{
    /// <summary>A repeat of the properties event within this time is a duplicate: some players send every change twice.</summary>
    public const long DuplicateWindowHns = 10_000_000;

    /// <summary>A same-properties event is a restart if the timeline resets within this time.</summary>
    public const long RestartConfirmHns = 5_000_000;

    private readonly List<TrackEvent> _out = [];

    private TrackInfo? _current;
    private long _lastMediaHns = long.MinValue;
    private bool? _playing;
    private double? _lastPosition;
    private long _lastPositionHns;
    private double? _lastDuration;
    private (long Hns, TrackInfo Track, double? PositionBefore)? _restart;

    /// <summary>What the interpreter currently believes is loaded.</summary>
    public TrackInfo? Current => _current;

    public void Add(MonitorEvent e)
    {
        Advance(e.Hns);
        switch (e.Kind)
        {
            case MonitorEventKind.SmtcSession:
                if (e.SessionPresent != true)
                {
                    _restart = null;
                    _playing = null;
                    if (_current is { IsPlaceholder: false }) Emit(new TrackEvent(e.Hns, TrackEventKind.NothingPlaying));
                    _current = null;
                }
                break;

            case MonitorEventKind.SmtcMedia:
                OnSmtcMedia(e);
                break;

            case MonitorEventKind.SmtcPlayback:
                OnPlayback(e);
                break;

            case MonitorEventKind.SmtcTimeline:
                OnTimeline(e);
                break;
        }
    }

    /// <summary>Settles anything waiting on later events: a restart that saw no timeline reset by now isn't one.</summary>
    public void Advance(long nowHns)
    {
        if (_restart is { } r && nowHns - r.Hns > RestartConfirmHns)
            _restart = null;
    }

    /// <summary>The song-level events produced so far, in the order they were decided (not always time order).</summary>
    public List<TrackEvent> Take()
    {
        var result = new List<TrackEvent>(_out);
        _out.Clear();
        return result;
    }

    private void OnSmtcMedia(MonitorEvent e)
    {
        if (e.Title is null && e.Detail is not null) return; // the properties couldn't be read
        var info = TrackInfo.From(e.Title, e.Artist, e.AlbumTitle);
        if (e.IsInitial || _current is null)
        {
            _current = info;
            _lastMediaHns = e.Hns;
            _lastDuration = null;
            if (info.IsPlaceholder)
            {
                Emit(new TrackEvent(e.Hns, TrackEventKind.NothingPlaying));
            }
            else
            {
                double? position = _lastPositionHns != 0 && Math.Abs(e.Hns - _lastPositionHns) < 10_000_000 ? _lastPosition : null;
                Emit(new TrackEvent(e.Hns, TrackEventKind.TrackStarted) { Track = info, IsInitial = true, Playing = _playing, Position = position });
            }
            return;
        }

        if (info.Key != _current.Key)
        {
            _restart = null;
            _current = info;
            _lastMediaHns = e.Hns;
            _lastDuration = null;
            _lastPosition = null;
            Emit(info.IsPlaceholder
                ? new TrackEvent(e.Hns, TrackEventKind.NothingPlaying)
                : new TrackEvent(e.Hns, TrackEventKind.TrackStarted) { Track = info });
            return;
        }

        // The same properties again: the change's duplicate, a metadata refresh, or a restart.
        if (e.Hns - _lastMediaHns < DuplicateWindowHns) return;
        _lastMediaHns = e.Hns;
        if (!info.IsPlaceholder) _restart = (e.Hns, info, _lastPosition);
    }

    private void OnPlayback(MonitorEvent e)
    {
        bool? playing = e.State switch
        {
            PlaybackState.Playing => true,
            PlaybackState.Paused or PlaybackState.Stopped => false,
            _ => null,
        };
        if (playing is null) return;
        if (!e.IsInitial && _playing is not null && playing != _playing)
            Emit(new TrackEvent(e.Hns, playing.Value ? TrackEventKind.Resumed : TrackEventKind.Paused));
        else if (!e.IsInitial && _playing is null && playing == false && _current is not null)
            Emit(new TrackEvent(e.Hns, TrackEventKind.Paused));
        _playing = playing;
    }

    private void OnTimeline(MonitorEvent e)
    {
        // A restart shows as the timeline going back to the start, with the duration unknown for a moment.
        if (_restart is { } r && e.Position is { } p && p < 1.0 && (e.Duration is 0 || r.PositionBefore is >= 2.0))
        {
            Emit(new TrackEvent(r.Hns, TrackEventKind.TrackStarted) { Track = r.Track, IsRestart = true });
            _restart = null;
            _lastDuration = null;
        }

        if (e.Duration is > 0 && e.Duration != _lastDuration && _current is { IsPlaceholder: false })
        {
            _lastDuration = e.Duration;
            Emit(new TrackEvent(e.Hns, TrackEventKind.DurationKnown) { Duration = e.Duration });
        }

        if (e.Position is { } position)
        {
            _lastPosition = position;
            _lastPositionHns = e.Hns;
            bool playing = e.State == PlaybackState.Playing || (e.State is null && _playing == true);
            // Paused positions matter too: in some players, dragging the progress bar pauses while the position jumps.
            if (_current is { IsPlaceholder: false })
                Emit(new TrackEvent(e.Hns, TrackEventKind.Position) { Position = position, Playing = playing });
        }
    }

    private void Emit(TrackEvent e) => _out.Add(e);
}
