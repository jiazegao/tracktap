using TrackTap.Core.Capture;

namespace TrackTap.Tests;

public class GapDetectorTests
{
    private const long Start = 10_000_000;
    private const int Loud = 10_000;

    [Fact]
    public void ContinuousPacketsHaveNoJumps()
    {
        var detector = new GapDetector();
        for (int i = 0; i < 1000; i++)
            Assert.Null(detector.Next(Packets.Make(0, i, Start), i * 441, Loud));
    }

    [Fact]
    public void JumpBetweenLoudPacketsIsAudibleLoss()
    {
        var detector = new GapDetector();
        detector.Next(Packets.Make(0, 0, Start), 0, Loud);
        detector.Next(Packets.Make(0, 1, Start), 441, Loud);
        // Packet 2 arrives stamped 20 ms later than packet 1 ended: two packets' worth of audio never arrived.
        var jump = detector.Next(Packets.Make(0, 2, Start, extraDelayHns: 200_000), 882, Loud);

        Assert.NotNull(jump);
        Assert.Equal(JumpKind.AudibleLoss, jump.Value.Kind);
        Assert.Equal(200_000, jump.Value.JumpHns);
        Assert.Equal(20.0, jump.Value.JumpMs, 6);
        Assert.Equal(882, jump.Value.SessionFrame);
        Assert.Equal(2, jump.Value.PacketIndex);
        Assert.Equal(0, jump.Value.Stream);
    }

    [Theory]
    [InlineData(0, Loud)]
    [InlineData(Loud, 0)]
    [InlineData(GapDetector.QuietPeak, Loud)]
    public void JumpNextToQuietAudioIsBenign(int peakBefore, int peakAfter)
    {
        // The target's stream starting or stopping makes a 6–12 ms jump next to digital silence (as measured).
        var detector = new GapDetector();
        detector.Next(Packets.Make(0, 0, Start), 0, peakBefore);
        var jump = detector.Next(Packets.Make(0, 1, Start, extraDelayHns: 64_000), 441, peakAfter);

        Assert.Equal(JumpKind.Benign, jump?.Kind);
    }

    [Fact]
    public void JumpsUpToTwoMillisecondsAreIgnored()
    {
        var detector = new GapDetector();
        detector.Next(Packets.Make(0, 0, Start), 0, Loud);
        Assert.Null(detector.Next(Packets.Make(0, 1, Start, extraDelayHns: 20_000), 441, Loud));

        // The comparison is against the previous packet, so the 2 ms above doesn't accumulate.
        Assert.NotNull(detector.Next(Packets.Make(0, 2, Start, extraDelayHns: 20_000 + 20_001), 882, Loud));
    }

    [Fact]
    public void BackwardJumpIsReported()
    {
        var detector = new GapDetector();
        detector.Next(Packets.Make(0, 0, Start), 0, Loud);
        var jump = detector.Next(Packets.Make(0, 1, Start, extraDelayHns: -30_000), 441, Loud);

        Assert.Equal(JumpKind.Backward, jump?.Kind);
        Assert.Equal(-30_000, jump?.JumpHns);
    }

    [Fact]
    public void PacketsOfDifferentStreamsAreNotCompared()
    {
        var detector = new GapDetector();
        detector.Next(Packets.Make(0, 0, Start), 0, Loud);
        detector.Next(Packets.Make(0, 1, Start), 441, Loud);
        // Stream 1 starts five seconds later; that's a new stream, not lost audio.
        Assert.Null(detector.Next(Packets.Make(1, 0, Start + 50_000_000), 882, Loud));
        Assert.Null(detector.Next(Packets.Make(1, 1, Start + 50_000_000), 1323, Loud));
    }

    [Fact]
    public void PacketWithoutTimestampBreaksTheComparison()
    {
        var detector = new GapDetector();
        detector.Next(Packets.Make(0, 0, Start), 0, Loud);
        var unstamped = Packets.Make(0, 1, Start) with { QpcPositionHns = 0 };
        Assert.Null(detector.Next(unstamped, 441, Loud));
        // Nothing to compare packet 2 with, however far it is.
        Assert.Null(detector.Next(Packets.Make(0, 2, Start, extraDelayHns: 500_000), 882, Loud));

        var flagged = Packets.Make(0, 3, Start, flags: PacketFlags.TimestampError, extraDelayHns: 500_000);
        Assert.Null(detector.Next(flagged, 1323, Loud));
    }

    [Fact]
    public void ExpectedPositionFollowsThePacketsLength()
    {
        // 480 frames last 108,843.5 hns; the next packet starts there.
        var detector = new GapDetector();
        var first = new CapturePacket(0, 0, 0, 480, PacketFlags.None, 0, Start, Start);
        detector.Next(first, 0, Loud);
        var next = new CapturePacket(0, 1, 480, 441, PacketFlags.None, 480, Start + 108_844, Start);
        Assert.Null(detector.Next(next, 480, Loud));
    }

    [Theory]
    [InlineData(0, true)]
    [InlineData(32, true)]
    [InlineData(33, false)]
    [InlineData(32768, false)]
    public void QuietMeansAboutMinus60Dbfs(int peak, bool quiet) => Assert.Equal(quiet, GapDetector.IsQuiet(peak));
}
