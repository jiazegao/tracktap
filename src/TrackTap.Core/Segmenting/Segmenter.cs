using TrackTap.Core.Capture;
using TrackTap.Core.Monitoring;
using TrackTap.Core.Recording;
using TrackTap.Core.Storage;

namespace TrackTap.Core.Segmenting;

/// <summary>The cut rules' constants (docs/architecture.md, "Cutting rules" and "Song status").</summary>
public sealed class SegmenterOptions
{
    /// <summary>The media controls' event comes about 5 ms before the audio boundary, in the player this was measured with.</summary>
    public long BoundaryOffsetHns { get; init; } = 50_000;

    /// <summary>An event is applied once this much audio after it has been captured and written.</summary>
    public long SettleHns { get; init; } = 20_000_000;

    /// <summary>Digital silence: peak at most 4 LSB (about −78 dBFS). Windows' dither alone gives ±1.</summary>
    public int SilencePeak { get; init; } = 4;

    /// <summary>Quiet: peak at most −60 dBFS.</summary>
    public int QuietPeak { get; init; } = 32;

    /// <summary>Loud: peak at least −40 dBFS.</summary>
    public int LoudPeak { get; init; } = 328;

    public double SnapWindowSeconds { get; init; } = 0.05;

    /// <summary>
    /// A song's start is trimmed up to its first sample above this (−60 dBFS). While a player loads or buffers a
    /// track it can play seconds of near-silence (about −73 dBFS was seen) with the position at 0 or stalled, so
    /// near-silence before the first real sound isn't the song.
    /// </summary>
    public int LeadingTrimPeak { get; init; } = 32;

    /// <summary>At most this much is trimmed from a song's start (3.2 s of loading was seen).</summary>
    public double MaxLeadingTrimSeconds { get; init; } = 5;
    public double PauseSearchSeconds { get; init; } = 0.5;
    public double PauseDefaultSeconds { get; init; } = 0.04;
    public double ResumeSearchSeconds { get; init; } = 1.0;
    public double ResumeDefaultSeconds { get; init; } = 0.1;
    public double LengthToleranceSeconds { get; init; } = 2;
    public double SeekToleranceSeconds { get; init; } = 1.5;
    public double JoinedThresholdSeconds { get; init; } = 1.5;
    public double MinSongSeconds { get; init; } = 1;

    /// <summary>
    /// The track that was already loaded when the recording began names the first segment, if its event comes within
    /// this time of the first audio. Later than that, the media session appeared during the recording, and its track
    /// starts a segment of its own.
    /// </summary>
    public double InitialNameSeconds { get; init; } = 5;

    /// <summary>Sound that no track covers is kept as a recording of its own; this much silence ends one.</summary>
    public double UntitledSilenceSeconds { get; init; } = 10;

    /// <summary>Recordings without a track shorter than this are dropped: notification sounds and the like.</summary>
    public double UntitledMinSeconds { get; init; } = 5;

    /// <summary>A recording without a track starts this long before its first sound, and ends <see cref="UntitledTailSeconds"/> after its last.</summary>
    public double UntitledLeadSeconds { get; init; } = 0.1;

    public double UntitledTailSeconds { get; init; } = 0.2;
}

/// <summary>
/// Cuts the recording into songs from the interpreted track events, the packets' timestamps and the audio itself
/// (docs/architecture.md, "Cutting rules"). Sound that no track covers is cut at long silences instead, into
/// untitled recordings. Pure logic on one thread: feed packets, losses and track events, call <see cref="Advance"/>
/// regularly and <see cref="Finish"/> at the end, and collect <see cref="TakeFinished"/>.
/// </summary>
public sealed class Segmenter
{
    private const int Window = CaptureFormat.SampleRate / 100; // 10 ms
    private const int Step = CaptureFormat.SampleRate / 1000;  // 1 ms
    private const int QuietWindow = CaptureFormat.SampleRate / 50; // 20 ms

    private sealed class Open
    {
        public long StartFrame;
        public long StartHns;
        public TrackInfo? Track;
        public bool Nothing;
        public bool AtRecordingStart;
        public bool PlayingAtStart;
        public double? Duration;
        public bool JoinedMidSong;
        public bool Seeked;
        public bool PositionSeen;
        public (long Hns, double Position, bool Playing)? LastPosition;
        public readonly List<(long Hns, bool Playing)> Toggles = [];

        // While no track covers the segment (Track is null): how far it has been scanned for sound, the run of
        // sound in progress (-1 for none), and where the last untitled recording cut from it ended.
        public long ScanFrame = -1;
        public long RunStart = -1;
        public long RunStartHns;
        public long RunLastSound;
        public long UntitledFloor;
    }

    private readonly IAudioSource _audio;
    private readonly SegmenterOptions _o;
    private readonly PacketTimeline _timeline = new();
    private readonly List<TrackEvent> _pending = [];
    private readonly List<long> _losses = [];
    private readonly List<long> _streamStarts = [];
    private readonly List<Segment> _finished = [];
    private readonly List<string> _notes = [];
    private short[]? _scanBuffer;
    private Open? _open;
    private bool? _playing;
    private int _lastStream = -1;
    private long _endFrame;
    private int _number;

    public Segmenter(IAudioSource audio, SegmenterOptions? options = null)
    {
        _audio = audio;
        _o = options ?? new SegmenterOptions();
    }

    /// <summary>Events waiting for enough audio after them.</summary>
    public int PendingCount => _pending.Count;

    /// <summary>The song being recorded now, if any.</summary>
    public TrackInfo? CurrentTrack => _open?.Track;

    public void AddPacket(in PacketRecord packet)
    {
        if (_open is null && _lastStream < 0)
        {
            _open = new Open
            {
                StartFrame = packet.SessionFrame,
                StartHns = packet.QpcPositionHns,
                AtRecordingStart = true,
                PlayingAtStart = _playing ?? true,
            };
        }
        if (packet.Stream != _lastStream)
        {
            if (_lastStream >= 0) _streamStarts.Add(packet.SessionFrame);
            _lastStream = packet.Stream;
        }
        _timeline.Add(packet);
        _endFrame = packet.EndFrame;
    }

    /// <summary>Audible audio was lost just before <paramref name="sessionFrame"/>.</summary>
    public void AddLoss(long sessionFrame) => _losses.Add(sessionFrame);

    public void Add(TrackEvent e)
    {
        int i = _pending.Count;
        while (i > 0 && _pending[i - 1].Hns > e.Hns) i--;
        _pending.Insert(i, e);
    }

    public void AddRange(IEnumerable<TrackEvent> events)
    {
        foreach (var e in events) Add(e);
    }

    /// <summary>Applies every event that now has enough audio after it, then scans what no track covers for sound.</summary>
    public void Advance()
    {
        while (_pending.Count > 0 && IsSettled(_pending[0].Hns))
        {
            var e = _pending[0];
            _pending.RemoveAt(0);
            Apply(e);
        }
        if (_open is { Track: null } open)
        {
            // Like the events, the scan stays behind the audio that has arrived, and never passes an event that isn't
            // applied yet: that event may name or cut what comes after it.
            long limit = Math.Min(_audio.EndFrame, _endFrame) - Frames(_o.SettleHns / 1e7);
            if (_pending.Count > 0) limit = Math.Min(limit, FrameOf(_pending[0].Hns));
            ScanUntitled(open, limit, closing: false);
        }
    }

    /// <summary>The recording has stopped: applies what's left and closes the song in progress.</summary>
    public void Finish()
    {
        foreach (var e in _pending) Apply(e);
        _pending.Clear();
        Close(_endFrame, _timeline.EndHns ?? 0, finishing: true);
    }

    public List<Segment> TakeFinished()
    {
        var result = new List<Segment>(_finished);
        _finished.Clear();
        return result;
    }

    /// <summary>Notes for the log, such as segments dropped as silent.</summary>
    public List<string> TakeNotes()
    {
        var result = new List<string>(_notes);
        _notes.Clear();
        return result;
    }

    private bool IsSettled(long hns)
    {
        long need = hns + _o.SettleHns;
        if (_timeline.EndHns is not { } end || end < need) return false;
        return _audio.EndFrame >= FrameOf(need);
    }

    private static int Frames(double seconds) => (int)Math.Round(seconds * CaptureFormat.SampleRate);

    /// <summary>The session frame playing at a QPC time, through the packets' own stamps.</summary>
    private long FrameOf(long hns)
    {
        if (_timeline.FrameAt(hns) is { } frame) return (long)Math.Round(frame);
        if (_timeline.FirstHns is { } first && hns < first) return _timeline.FirstFrame ?? 0;
        return _endFrame;
    }

    private void Apply(TrackEvent e)
    {
        switch (e.Kind)
        {
            case TrackEventKind.TrackStarted:
                if (e.Playing is { } playingNow) _playing = playingNow;
                if (e.IsInitial && _open is { AtRecordingStart: true, Nothing: false }
                    && e.Hns - _open.StartHns <= (long)(_o.InitialNameSeconds * 1e7))
                {
                    // The track that was loaded when the recording began: name the first segment, don't cut.
                    _open.Track = e.Track;
                    if (e.Playing is { } p) _open.PlayingAtStart = p;
                    if (e.Position is { } position) NotePosition(_open, e.Hns, position, e.Playing ?? _playing != false);
                    return;
                }
                StartSegment(e, nothing: false);
                break;

            case TrackEventKind.NothingPlaying:
                StartSegment(e, nothing: true);
                break;

            case TrackEventKind.Paused:
                _playing = false;
                if (_open is not null)
                {
                    _open.Toggles.Add((e.Hns, false));
                    _open.LastPosition = null;
                }
                break;

            case TrackEventKind.Resumed:
                _playing = true;
                if (_open is not null)
                {
                    _open.Toggles.Add((e.Hns, true));
                    _open.LastPosition = null;
                }
                break;

            case TrackEventKind.DurationKnown:
                if (_open is { Track: not null }) _open.Duration = e.Duration;
                break;

            case TrackEventKind.Position:
                if (_open is not null && e.Position is { } pos) NotePosition(_open, e.Hns, pos, e.Playing ?? _playing != false);
                break;
        }
    }

    private void StartSegment(TrackEvent e, bool nothing)
    {
        var (previousEnd, nextStart) = PreciseBoundary(e.Hns);
        Close(previousEnd, e.Hns, finishing: false);
        _open = new Open
        {
            StartFrame = nextStart,
            StartHns = e.Hns,
            Track = nothing ? null : e.Track,
            Nothing = nothing,
            PlayingAtStart = _playing ?? true,
        };
        if (!nothing && e.Position is { } position) NotePosition(_open, e.Hns, position, e.Playing ?? _playing != false);
    }

    /// <summary>
    /// A song that begins here should report a position near 0. After that the position should keep up with the
    /// clock while playing and stand still while paused; a jump ahead or back means a seek. Falling behind is not a
    /// seek: SMTC's position lagged the audio by 2 s after a resume, and a real stall shows in the length anyway.
    /// </summary>
    private void NotePosition(Open open, long hns, double position, bool playing)
    {
        if (!open.PositionSeen)
        {
            open.PositionSeen = true;
            double sinceStart = open.Toggles.Count == 0 && open.PlayingAtStart && playing ? Math.Max(0, (hns - open.StartHns) / 1e7) : 0;
            if (position - sinceStart > _o.JoinedThresholdSeconds) open.JoinedMidSong = true;
        }
        else if (open.LastPosition is { } last && last.Playing == playing)
        {
            double expected = playing ? last.Position + (hns - last.Hns) / 1e7 : last.Position;
            if (position - expected > _o.SeekToleranceSeconds || position < last.Position - _o.SeekToleranceSeconds)
                open.Seeked = true;
        }
        open.LastPosition = (hns, position, playing);
    }

    /// <summary>Cutting rules 1–3: the event time plus 5 ms, snapped to a loud onset just before it, or extended over the old song's last sound just after it.</summary>
    private (long PreviousEnd, long NextStart) PreciseBoundary(long hns)
    {
        long floor = _open?.StartFrame ?? 0;
        long b = Math.Max(FrameOf(hns + _o.BoundaryOffsetHns), floor);
        int snap = Frames(_o.SnapWindowSeconds);
        var w = AudioWindow.Load(_audio, b - snap - Window, b + snap + QuietWindow + Window);

        for (long f = b - snap; f <= b; f += Step)
        {
            if (w.AllAtMost(f - Window, f, _o.QuietPeak) && w.AnyAbove(f, f + Window, _o.LoudPeak))
            {
                long onset = Math.Max(w.FirstAbove(f, f + Window, _o.QuietPeak) ?? f, floor);
                return (onset, onset);
            }
        }

        if (w.AnyAbove(b - Window, b, _o.SilencePeak))
        {
            for (long f = b; f <= b + snap; f += Step)
                if (w.AllAtMost(f, f + QuietWindow, _o.SilencePeak)) return (f, f);
        }
        return (b, b);
    }

    /// <summary>Cutting rule 5: where the audio goes silent after a Paused event.</summary>
    private long PauseCut(long hns, long lo, long hi)
    {
        long f0 = Math.Clamp(FrameOf(hns), lo, hi);
        long searchEnd = Math.Min(hi, f0 + Frames(_o.PauseSearchSeconds));
        var w = AudioWindow.Load(_audio, f0, searchEnd + Window);
        for (long f = f0; f <= searchEnd; f += Step)
            if (w.AllAtMost(f, f + Window, _o.SilencePeak)) return f;
        return Math.Min(hi, f0 + Frames(_o.PauseDefaultSeconds));
    }

    /// <summary>Cutting rule 5: where the audio returns after a Playing event.</summary>
    private long ResumeCut(long hns, long lo, long hi)
    {
        long f0 = Math.Clamp(FrameOf(hns), lo, hi);
        long searchEnd = Math.Min(hi, f0 + Frames(_o.ResumeSearchSeconds));
        return AudioScan.FirstAbove(_audio, f0, searchEnd, _o.SilencePeak) ?? Math.Min(hi, f0 + Frames(_o.ResumeDefaultSeconds));
    }

    private void Close(long end, long endHns, bool finishing)
    {
        var o = _open;
        if (o is null) return;
        _open = null;
        end = Math.Max(end, o.StartFrame);

        if (o.Track is null)
        {
            // No track covers this stretch: what sound it holds becomes untitled recordings.
            ScanUntitled(o, end, closing: true);
            TrimHistory(end);
            return;
        }

        // The audio to keep: the playing stretches, with paused ones cut out.
        var parts = new List<FrameRange>();
        bool playing = o.PlayingAtStart;
        long cursor = playing ? o.StartFrame : -1;
        foreach (var (hns, nowPlaying) in o.Toggles)
        {
            if (nowPlaying == playing) continue;
            if (!nowPlaying)
            {
                long cut = PauseCut(hns, o.StartFrame, end);
                if (cursor >= 0 && cut > cursor) parts.Add(new FrameRange(cursor, cut));
                cursor = -1;
            }
            else
            {
                cursor = ResumeCut(hns, o.StartFrame, end);
            }
            playing = nowPlaying;
        }
        if (playing && cursor >= 0 && end > cursor) parts.Add(new FrameRange(cursor, end));
        TrimLeadingSilence(parts);

        long frames = parts.Sum(p => p.Frames);
        double seconds = frames / (double)CaptureFormat.SampleRate;
        bool hasSound = parts.Any(p => AudioScan.FirstAbove(_audio, p.Start, p.End, _o.QuietPeak) is not null);
        if (seconds < _o.MinSongSeconds || !hasSound)
        {
            _notes.Add($"dropped {o.Track}: {seconds:F1} s{(hasSound ? "" : ", no sound above -60 dBFS")}");
            TrimHistory(end);
            return;
        }

        var issues = SegmentIssues.None;
        if (o.Duration is null) issues |= SegmentIssues.UnknownDuration;
        if (o.Duration is { } duration)
        {
            if (seconds < duration - _o.LengthToleranceSeconds) issues |= SegmentIssues.Shorter;
            else if (seconds > duration + _o.LengthToleranceSeconds) issues |= SegmentIssues.Longer;
        }
        // Sound in the recording's first quarter second means it began while a song was playing. (A new capture
        // stream starts with up to ~30 ms of silence and a 10 ms fade-in, so the very first frames don't tell.)
        if (o.AtRecordingStart && o.PlayingAtStart
            && AudioScan.FirstAbove(_audio, o.StartFrame, o.StartFrame + Frames(0.25), _o.QuietPeak) is not null)
            o.JoinedMidSong = true;
        if (o.JoinedMidSong) issues |= SegmentIssues.JoinedMidSong;
        if (o.Seeked) issues |= SegmentIssues.Seeked;
        if (parts.Count > 1) issues |= SegmentIssues.Paused;
        if (_losses.Any(f => parts.Any(p => f >= p.Start && f < p.End))) issues |= SegmentIssues.LostAudio;
        if (_streamStarts.Any(f => f > o.StartFrame && f < end)) issues |= SegmentIssues.CaptureInterrupted;
        if (finishing && (issues & (SegmentIssues.Shorter | SegmentIssues.UnknownDuration)) != 0)
            issues |= SegmentIssues.StoppedMidSong;

        var status = (issues & Segment.IncompleteIssues) != 0 ? SegmentStatus.Incomplete
                   : (issues & SegmentIssues.Paused) != 0 ? SegmentStatus.Altered
                   : SegmentStatus.Complete;
        _finished.Add(new Segment(++_number, o.Track, parts, o.StartFrame, end, o.Duration, status, issues, o.StartHns, endHns));
        TrimHistory(end);
    }

    /// <summary>
    /// Scans the part of an untitled stretch that hasn't been scanned yet, up to <paramref name="upTo"/>, in 20 ms
    /// windows (docs/architecture.md, "Sound without track names"). A window above −60 dBFS is sound; a run of sound
    /// followed by enough silence is cut out as a recording. When the stretch is closing, the run in progress is cut
    /// out too.
    /// </summary>
    private void ScanUntitled(Open o, long upTo, bool closing)
    {
        upTo = Math.Min(upTo, _audio.EndFrame);
        if (o.ScanFrame < o.StartFrame)
        {
            o.ScanFrame = o.StartFrame;
            o.UntitledFloor = o.StartFrame;
        }
        int silence = Frames(_o.UntitledSilenceSeconds);
        // One buffer for the whole session: this runs while the capture does, so it mustn't feed the garbage collector.
        _scanBuffer ??= new short[CaptureFormat.SampleRate * CaptureFormat.Channels];
        while (o.ScanFrame < upTo)
        {
            long want = Math.Min(upTo - o.ScanFrame, _scanBuffer.Length / CaptureFormat.Channels);
            if (!closing) want -= want % QuietWindow; // whole windows only; the rest waits for more audio
            if (want <= 0) break;
            int got = _audio.Read(o.ScanFrame, _scanBuffer.AsSpan(0, (int)want * CaptureFormat.Channels));
            if (!closing) got -= got % QuietWindow;
            if (got <= 0) break;
            for (int at = 0; at < got; at += QuietWindow)
            {
                int n = Math.Min(QuietWindow, got - at);
                bool sound = false;
                for (int i = at * CaptureFormat.Channels, to = (at + n) * CaptureFormat.Channels; i < to; i++)
                {
                    int sample = _scanBuffer[i];
                    if (sample > _o.QuietPeak || sample < -_o.QuietPeak)
                    {
                        sound = true;
                        break;
                    }
                }
                long windowStart = o.ScanFrame + at, windowEnd = windowStart + n;
                if (sound)
                {
                    if (o.RunStart < 0)
                    {
                        o.RunStart = windowStart;
                        o.RunStartHns = _timeline.TimeAt(windowStart) ?? o.StartHns + CaptureFormat.FramesToHns(windowStart - o.StartFrame);
                    }
                    o.RunLastSound = windowEnd;
                }
                else if (o.RunStart >= 0 && windowEnd - o.RunLastSound >= silence)
                {
                    FinishUntitled(o, windowEnd);
                }
            }
            o.ScanFrame += got;
        }
        if (closing)
        {
            if (o.RunStart >= 0) FinishUntitled(o, upTo);
        }
        else
        {
            TrimHistory(o.RunStart >= 0 ? o.RunStart : o.ScanFrame);
        }
    }

    /// <summary>Cuts the run of sound in progress out as an untitled recording, unless it is too short to be worth keeping.</summary>
    /// <param name="limit">The recording can't reach past this frame.</param>
    private void FinishUntitled(Open o, long limit)
    {
        long start = Math.Max(o.RunStart - Frames(_o.UntitledLeadSeconds), o.UntitledFloor);
        long end = Math.Min(o.RunLastSound + Frames(_o.UntitledTailSeconds), limit);
        long startHns = o.RunStartHns - CaptureFormat.FramesToHns(o.RunStart - start);
        o.RunStart = -1;
        if (end <= start) return;
        o.UntitledFloor = end;
        double seconds = (end - start) / (double)CaptureFormat.SampleRate;
        if (seconds < _o.UntitledMinSeconds)
        {
            if (seconds >= _o.MinSongSeconds)
                _notes.Add($"dropped {seconds:F1} s of sound without a track name (shorter than {_o.UntitledMinSeconds:0.#} s)");
            return;
        }

        var issues = SegmentIssues.None;
        if (_losses.Any(f => f >= start && f < end)) issues |= SegmentIssues.LostAudio;
        if (_streamStarts.Any(f => f > start && f < end)) issues |= SegmentIssues.CaptureInterrupted;
        long endHns = _timeline.TimeAt(end - 1) is { } last ? last + CaptureFormat.FramesToHns(1) : startHns + CaptureFormat.FramesToHns(end - start);
        _finished.Add(new Segment(++_number, null, [new FrameRange(start, end)], start, end, null, SegmentStatus.Untitled, issues, startHns, endHns));
    }

    /// <summary>Cutting rule 4: each song's leading near-silence (below −60 dBFS) goes, up to 5 s; a part that is all near-silence goes too.</summary>
    private void TrimLeadingSilence(List<FrameRange> parts)
    {
        int limit = Frames(_o.MaxLeadingTrimSeconds);
        while (parts.Count > 0)
        {
            var part = parts[0];
            long scanTo = Math.Min(part.End, part.Start + limit);
            if (AudioScan.FirstAbove(_audio, part.Start, scanTo, _o.LeadingTrimPeak) is { } sound)
            {
                parts[0] = new FrameRange(sound, part.End);
                return;
            }
            if (scanTo < part.End) return; // silent for longer than the limit: a silent intro, so keep it
            parts.RemoveAt(0);
        }
    }

    /// <summary>Forgets packets, losses and stream starts well before the next song, so a long session stays small.</summary>
    private void TrimHistory(long frame)
    {
        long keepFrom = frame - 30L * CaptureFormat.SampleRate;
        _timeline.TrimBefore(keepFrom);
        _losses.RemoveAll(f => f < keepFrom);
        _streamStarts.RemoveAll(f => f < keepFrom);
    }
}
