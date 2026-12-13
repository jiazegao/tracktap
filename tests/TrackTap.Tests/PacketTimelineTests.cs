using TrackTap.Core.Capture;
using TrackTap.Core.Recording;
using TrackTap.Core.Storage;

namespace TrackTap.Tests;

public class PacketTimelineTests
{
    private const long Start = 1_000_000;

    /// <summary>Ten 10 ms packets of stream 0 from <see cref="Start"/>, then (optionally) a jump and five more.</summary>
    private static PacketTimeline Timeline(long jumpHns = 0)
    {
        var timeline = new PacketTimeline();
        for (int i = 0; i < 10; i++)
            timeline.Add(new PacketRecord(i * 441L, 441, PacketFlags.None, 0, Start + i * 100_000L, 0, 0));
        if (jumpHns > 0)
        {
            for (int i = 10; i < 15; i++)
                timeline.Add(new PacketRecord(i * 441L, 441, PacketFlags.None, 0, Start + i * 100_000L + jumpHns, 0, 0));
        }
        return timeline;
    }

    [Fact]
    public void InterpolatesInsideAPacket()
    {
        var timeline = Timeline();
        Assert.Equal(882.0, timeline.FrameAt(Start + 200_000));
        Assert.Equal(882 + 220.5, timeline.FrameAt(Start + 250_000)!.Value, 6);
    }

    [Fact]
    public void NeverExtrapolates()
    {
        var timeline = Timeline();
        Assert.Null(timeline.FrameAt(Start - 1));
        Assert.Equal(4409.996, timeline.FrameAt(Start + 1_000_000 - 1)!.Value, 3);
        Assert.Null(timeline.FrameAt(Start + 1_000_000));
    }

    [Fact]
    public void ATimeInAGapMapsToTheFirstFrameAfterIt()
    {
        // 12 ms of timeline missing before packet 10: nothing was captured for that time.
        var timeline = Timeline(jumpHns: 120_000);
        Assert.Equal(4410.0, timeline.FrameAt(Start + 1_000_000 + 50_000));
        Assert.Equal(4410.0, timeline.FrameAt(Start + 1_000_000 + 120_000));
        Assert.Equal(4410 + 220.5, timeline.FrameAt(Start + 1_000_000 + 120_000 + 50_000)!.Value, 6);
    }

    [Fact]
    public void TimeAtIsTheInverse()
    {
        var timeline = Timeline(jumpHns: 120_000);
        Assert.Equal(Start + 250_000 - 113, timeline.TimeAt(2 * 441 + 220)); // 220 frames = 49,886.6 hns
        Assert.Equal(Start + 1_120_000, timeline.TimeAt(4410));
        Assert.Null(timeline.TimeAt(15 * 441));
    }

    [Fact]
    public void PacketsWithoutAStampAreSkipped()
    {
        var timeline = new PacketTimeline();
        timeline.Add(new PacketRecord(0, 441, PacketFlags.None, 0, 0, 0, 0));
        timeline.Add(new PacketRecord(441, 441, PacketFlags.TimestampError, 0, Start, 0, 0));
        Assert.Equal(0, timeline.Count);
    }

    [Fact]
    public void TrimBeforeForgetsOldPackets()
    {
        var timeline = Timeline();
        timeline.TrimBefore(882);
        Assert.Equal(8, timeline.Count);
        Assert.Null(timeline.FrameAt(Start + 150_000));
        Assert.Equal(882.0, timeline.FrameAt(Start + 200_000));
    }
}
