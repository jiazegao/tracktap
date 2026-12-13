namespace TrackTap.Core.Locator;

/// <summary>Chooses which candidate process to capture (docs/architecture.md, "Process locator").</summary>
public static class TargetSelector
{
    /// <summary>
    /// Keeps the current target while it runs, unless it has no Active session and another candidate has one.
    /// Otherwise prefers an Active session, then any session, then none; the newest process wins a tie.
    /// </summary>
    public static ProcessCandidate? Choose(TargetScan scan, TargetIdentity? current)
    {
        if (scan.Candidates.Count == 0) return null;

        var kept = current is { } id ? scan.Candidates.FirstOrDefault(c => c.Identity == id) : null;
        if (kept is not null)
        {
            if (scan.ActivityOf(kept.ProcessId) == SessionActivity.Active) return kept;
            var playing = Newest(scan.Candidates.Where(c => c.ProcessId != kept.ProcessId && scan.ActivityOf(c.ProcessId) == SessionActivity.Active));
            return playing ?? kept;
        }

        var best = scan.Candidates.Max(c => scan.ActivityOf(c.ProcessId));
        return Newest(scan.Candidates.Where(c => scan.ActivityOf(c.ProcessId) == best));
    }

    /// <summary>Pairs a chosen candidate with the session to report: its Active one if any, else its loudest.</summary>
    public static TargetInfo Describe(TargetScan scan, ProcessCandidate candidate)
    {
        var session = scan.Sessions
            .Where(s => s.ProcessId == candidate.ProcessId)
            .OrderByDescending(s => s.State)
            .ThenByDescending(s => s.MeterPeak)
            .FirstOrDefault();
        return new TargetInfo(candidate, session);
    }

    private static ProcessCandidate? Newest(IEnumerable<ProcessCandidate> candidates) =>
        candidates
            .OrderByDescending(c => c.StartTimeUtc ?? DateTime.MinValue)
            .ThenByDescending(c => c.ProcessId)
            .FirstOrDefault();
}
