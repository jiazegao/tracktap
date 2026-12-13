using TrackTap.Core.Library;
using TrackTap.Core.Segmenting;

namespace TrackTap.Core.Hosting;

public enum SongMark
{
    Complete,
    Altered,
    Incomplete,

    /// <summary>A recording of sound that no track covered.</summary>
    Untitled,
    NotKept,
    Failed,
}

/// <summary>Plain words for a song's outcome, for the app's list.</summary>
public static class SongText
{
    public static SongMark Mark(ExportResult r) => r.Outcome switch
    {
        ExportOutcome.Failed => SongMark.Failed,
        ExportOutcome.Discarded => SongMark.NotKept,
        _ => r.Segment.Status switch
        {
            SegmentStatus.Complete => SongMark.Complete,
            SegmentStatus.Altered => SongMark.Altered,
            SegmentStatus.Untitled => SongMark.Untitled,
            _ => SongMark.Incomplete,
        },
    };

    public static string MarkText(SongMark mark) => mark switch
    {
        SongMark.Complete => "Complete",
        SongMark.Altered => "Altered",
        SongMark.Incomplete => "Incomplete",
        SongMark.Untitled => "No track",
        SongMark.NotKept => "Not kept",
        _ => "Failed",
    };

    /// <summary>Why a song is altered, incomplete, not kept or failed, in a short sentence; "" for a complete song.</summary>
    public static string Reason(ExportResult r)
    {
        if (r.Outcome == ExportOutcome.Failed) return $"Couldn't be saved: {r.Detail}";
        var reasons = Issues(r.Segment.Issues);
        if (r.Outcome == ExportOutcome.Discarded)
            return $"Not kept: {r.Detail}{(reasons.Length > 0 ? $" ({reasons})" : "")}";
        if (r.Segment.Status == SegmentStatus.Untitled)
            return "The app named no track for this sound" + (reasons.Length > 0 ? $"; {reasons}" : "");
        return reasons.Length > 0 ? char.ToUpperInvariant(reasons[0]) + reasons[1..] : "";
    }

    /// <summary>"joined mid-song, skipped before the end", from the segmenter's flags.</summary>
    public static string Issues(SegmentIssues issues)
    {
        var words = new List<string>();
        if (issues.HasFlag(SegmentIssues.JoinedMidSong)) words.Add("joined mid-song");
        if (issues.HasFlag(SegmentIssues.StoppedMidSong)) words.Add("recording stopped mid-song");
        if (issues.HasFlag(SegmentIssues.Shorter)) words.Add("shorter than the song (skipped?)");
        if (issues.HasFlag(SegmentIssues.Longer)) words.Add("longer than the song (a stall?)");
        if (issues.HasFlag(SegmentIssues.Seeked)) words.Add("skipped within the song");
        if (issues.HasFlag(SegmentIssues.LostAudio)) words.Add("audio lost");
        if (issues.HasFlag(SegmentIssues.CaptureInterrupted)) words.Add("capture restarted");
        if (issues.HasFlag(SegmentIssues.UnknownDuration)) words.Add("length unknown");
        if (issues.HasFlag(SegmentIssues.Paused)) words.Add("a pause was cut out");
        return string.Join(", ", words);
    }

    /// <summary>"3:07", or "1:02:03" past an hour.</summary>
    public static string Length(double seconds)
    {
        var t = TimeSpan.FromSeconds(Math.Max(0, Math.Round(seconds)));
        return t.TotalHours >= 1 ? $"{(int)t.TotalHours}:{t.Minutes:D2}:{t.Seconds:D2}" : $"{t.Minutes}:{t.Seconds:D2}";
    }
}
