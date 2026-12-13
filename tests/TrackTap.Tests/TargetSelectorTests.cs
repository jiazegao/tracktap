using TrackTap.Core.Locator;

namespace TrackTap.Tests;

public class TargetSelectorTests
{
    private static readonly DateTime T0 = new(2026, 12, 12, 12, 0, 0, DateTimeKind.Utc);

    private static ProcessCandidate C(int pid, int minutes = 0) => new(pid, T0.AddMinutes(minutes), "Player.exe");

    private static AudioSessionInfo S(int pid, SessionActivity state, float meter = 0) => new(pid, "Speakers", state, 1, false, meter);

    private static TargetScan Scan(ProcessCandidate[] candidates, params AudioSessionInfo[] sessions) => new(candidates, sessions);

    [Fact]
    public void NoCandidateMeansNoTarget() => Assert.Null(TargetSelector.Choose(TargetScan.Empty, null));

    [Fact]
    public void PrefersAnActiveSession()
    {
        var scan = Scan([C(1, 3), C(2, 2), C(3, 1)], S(2, SessionActivity.Inactive), S(3, SessionActivity.Active));
        Assert.Equal(3, TargetSelector.Choose(scan, null)?.ProcessId);
    }

    [Fact]
    public void PrefersAnySessionToNone()
    {
        var scan = Scan([C(1, 5), C(2, 0)], S(2, SessionActivity.Inactive));
        Assert.Equal(2, TargetSelector.Choose(scan, null)?.ProcessId);
    }

    [Fact]
    public void TheNewestProcessWinsATie()
    {
        Assert.Equal(1, TargetSelector.Choose(Scan([C(1, 5), C(2, 0)]), null)?.ProcessId);
        // Without start times, the higher PID stands in for "newer".
        var unknown = Scan([new ProcessCandidate(7, null, "x.exe"), new ProcessCandidate(9, null, "x.exe")]);
        Assert.Equal(9, TargetSelector.Choose(unknown, null)?.ProcessId);
    }

    [Fact]
    public void KeepsTheCurrentTargetWhileItRuns()
    {
        var scan = Scan([C(1, 0), C(2, 5)], S(1, SessionActivity.Inactive), S(2, SessionActivity.Inactive));
        Assert.Equal(1, TargetSelector.Choose(scan, C(1, 0).Identity)?.ProcessId);
    }

    [Fact]
    public void KeepsAPlayingTargetEvenIfANewerOnePlays()
    {
        var scan = Scan([C(1, 0), C(2, 5)], S(1, SessionActivity.Active), S(2, SessionActivity.Active));
        Assert.Equal(1, TargetSelector.Choose(scan, C(1, 0).Identity)?.ProcessId);
    }

    [Fact]
    public void SwitchesWhenAnotherCandidatePlaysAndTheCurrentOneDoesNot()
    {
        var scan = Scan([C(1, 0), C(2, 5)], S(1, SessionActivity.Inactive), S(2, SessionActivity.Active));
        Assert.Equal(2, TargetSelector.Choose(scan, C(1, 0).Identity)?.ProcessId);
    }

    [Fact]
    public void AReusedPidIsANewProcess()
    {
        var current = C(5, 0).Identity;
        var reused = C(5, 30);
        var chosen = TargetSelector.Choose(Scan([reused]), current);
        Assert.Equal(reused, chosen);
        Assert.NotEqual(current, chosen!.Identity);
    }

    [Fact]
    public void DescribeReportsTheActiveSession()
    {
        var scan = Scan([C(1)], S(1, SessionActivity.Inactive, meter: 0.5f), S(1, SessionActivity.Active, meter: 0.1f), S(2, SessionActivity.Active));
        var info = TargetSelector.Describe(scan, C(1));
        Assert.Equal(SessionActivity.Active, info.Session?.State);
        Assert.Equal(0.1f, info.Session?.MeterPeak);
        Assert.Equal(SessionActivity.None, Scan([C(3)]).ActivityOf(3));
        Assert.Null(TargetSelector.Describe(Scan([C(3)]), C(3)).Session);
    }
}
