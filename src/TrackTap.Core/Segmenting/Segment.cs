using TrackTap.Core.Capture;
using TrackTap.Core.Monitoring;

namespace TrackTap.Core.Segmenting;

public enum SegmentStatus
{
    /// <summary>Recorded whole: its length matches its duration and nothing went wrong.</summary>
    Complete,

    /// <summary>Whole, but a pause was cut out of it, leaving a short fade.</summary>
    Altered,

    /// <summary>Not recorded whole; <see cref="Segment.Issues"/> says why.</summary>
    Incomplete,

    /// <summary>Sound that no track covered: a recording from its first sound to its last, with no name of its own.</summary>
    Untitled,
}

[Flags]
public enum SegmentIssues
{
    None = 0,

    /// <summary>The song was already under way when the recording or the segment began.</summary>
    JoinedMidSong = 1 << 0,

    /// <summary>The recording stopped before the song ended.</summary>
    StoppedMidSong = 1 << 1,

    /// <summary>More than the tolerance shorter than its duration: skipped, or cut off.</summary>
    Shorter = 1 << 2,

    /// <summary>More than the tolerance longer than its duration: a stall, or a seek back.</summary>
    Longer = 1 << 3,

    /// <summary>The position jumped by more than the time that passed.</summary>
    Seeked = 1 << 4,

    /// <summary>Audible audio was lost inside it (a timestamp jump with sound on both sides).</summary>
    LostAudio = 1 << 5,

    /// <summary>The capture stream restarted inside it.</summary>
    CaptureInterrupted = 1 << 6,

    /// <summary>A pause was cut out (the song is altered, not incomplete).</summary>
    Paused = 1 << 7,

    /// <summary>No duration was ever reported, so completeness can't be judged.</summary>
    UnknownDuration = 1 << 8,
}

/// <summary>A span of session frames, [Start, End).</summary>
public readonly record struct FrameRange(long Start, long End)
{
    public long Frames => End - Start;
}

/// <summary>
/// One song cut from the recording: the audio to keep (one part, or several around cut-out pauses), what it is, and
/// how whole it is. An untitled recording has no track.
/// </summary>
/// <param name="StartFrame">Where the cut before it fell, before trimming.</param>
/// <param name="EndFrame">Where the cut after it fell.</param>
/// <param name="StartHns">QPC time of the event that started it.</param>
/// <param name="EndHns">QPC time of the event that ended it.</param>
public sealed record Segment(
    int Number,
    TrackInfo? Track,
    IReadOnlyList<FrameRange> Parts,
    long StartFrame,
    long EndFrame,
    double? DurationSeconds,
    SegmentStatus Status,
    SegmentIssues Issues,
    long StartHns,
    long EndHns)
{
    public const SegmentIssues IncompleteIssues =
        SegmentIssues.JoinedMidSong | SegmentIssues.StoppedMidSong | SegmentIssues.Shorter | SegmentIssues.Longer |
        SegmentIssues.Seeked | SegmentIssues.LostAudio | SegmentIssues.CaptureInterrupted | SegmentIssues.UnknownDuration;

    public long Frames => Parts.Sum(p => p.Frames);

    public double Seconds => Frames / (double)CaptureFormat.SampleRate;

    public long FirstFrame => Parts.Count > 0 ? Parts[0].Start : StartFrame;

    public long LastFrame => Parts.Count > 0 ? Parts[^1].End : EndFrame;
}
