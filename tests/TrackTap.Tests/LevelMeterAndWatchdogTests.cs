using TrackTap.Core.Capture;

namespace TrackTap.Tests;

public class LevelMeterTests
{
    [Fact]
    public void EmptyMeterReadsZero()
    {
        var reading = new LevelMeter().Take(123);
        Assert.Equal(new LevelReading(0, 0, 0, 0, 123), reading);
        Assert.Equal(double.NegativeInfinity, reading.PeakDb);
    }

    [Fact]
    public void FullScaleSquareWaveReadsZeroDb()
    {
        var samples = new short[2000];
        for (int i = 0; i < samples.Length; i += 4)
        {
            samples[i] = samples[i + 1] = short.MaxValue;
            samples[i + 2] = samples[i + 3] = short.MinValue;
        }
        var meter = new LevelMeter();
        Assert.Equal(32768, meter.Add(samples));
        var reading = meter.Take(0);

        Assert.Equal(1.0, reading.PeakLeft, 6);
        Assert.Equal(1.0, reading.PeakRight, 6);
        Assert.Equal(1.0, reading.RmsLeft, 3);
        Assert.Equal(0.0, reading.PeakDb, 3);
    }

    [Fact]
    public void ChannelsAreMeasuredSeparately()
    {
        // A sine at half scale (−6 dBFS) on the left, silence on the right.
        const int frames = 44100;
        var samples = new short[frames * 2];
        for (int i = 0; i < frames; i++)
            samples[2 * i] = (short)Math.Round(16384 * Math.Sin(2 * Math.PI * 1000 * i / 44100.0));
        var meter = new LevelMeter();
        meter.Add(samples);
        Assert.Equal(frames, meter.Frames);
        var reading = meter.Take(0);

        Assert.Equal(0.5, reading.PeakLeft, 3);
        Assert.Equal(0.5 / Math.Sqrt(2), reading.RmsLeft, 3);
        Assert.Equal(0, reading.PeakRight);
        Assert.Equal(0, reading.RmsRight);
        Assert.Equal(-6.02, reading.PeakDb, 1);
    }

    [Fact]
    public void AddReturnsTheBlockPeakAndTakeStartsANewBlock()
    {
        var meter = new LevelMeter();
        Assert.Equal(300, meter.Add([100, -300, 50, 20]));
        Assert.Equal(1000, meter.Add([-1000, 0]));
        Assert.Equal(1000 / 32768f, meter.Take(0).PeakLeft, 6);
        Assert.Equal(0, meter.Frames);

        meter.Add([5, 5]);
        Assert.Equal(5 / 32768f, meter.Take(0).PeakLeft, 6);
    }
}

public class SilenceWatchdogTests
{
    private const float Playing = 0.5f;

    [Fact]
    public void RaisesOnceAfterTheRequiredTicks()
    {
        var watchdog = new SilenceWatchdog(requiredTicks: 5);
        for (int i = 0; i < 4; i++) Assert.False(watchdog.Tick(Playing, 0));
        Assert.True(watchdog.Tick(Playing, 0));
        Assert.False(watchdog.Tick(Playing, 0));
        Assert.False(watchdog.Tick(Playing, 1));
    }

    [Fact]
    public void CapturedSignalResetsTheCount()
    {
        var watchdog = new SilenceWatchdog(requiredTicks: 3);
        watchdog.Tick(Playing, 0);
        watchdog.Tick(Playing, 0);
        Assert.False(watchdog.Tick(Playing, 5000));
        Assert.False(watchdog.Tick(Playing, 0));
        Assert.False(watchdog.Tick(Playing, 0));
        Assert.True(watchdog.Tick(Playing, 0));
    }

    [Fact]
    public void RaisesAgainAfterRecovering()
    {
        var watchdog = new SilenceWatchdog(requiredTicks: 2);
        watchdog.Tick(Playing, 0);
        Assert.True(watchdog.Tick(Playing, 0));
        watchdog.Tick(Playing, 9000);
        watchdog.Tick(Playing, 0);
        Assert.True(watchdog.Tick(Playing, 0));
    }

    [Theory]
    [InlineData(0.001f, 0)] // the session itself is quiet (−60 dBFS)
    [InlineData(0.5f, 3)]   // something was captured, above dither
    public void NotSuspicious(float meter, int captured)
    {
        var watchdog = new SilenceWatchdog(requiredTicks: 1);
        Assert.False(watchdog.Tick(meter, captured));
    }

    [Fact]
    public void DitherCountsAsSilence()
    {
        var watchdog = new SilenceWatchdog(requiredTicks: 1);
        Assert.True(watchdog.Tick(Playing, SilenceWatchdog.SilentPeak));
    }

    [Fact]
    public void UnknownValuesAreNotSuspicious()
    {
        var watchdog = new SilenceWatchdog(requiredTicks: 1);
        Assert.False(watchdog.Tick(null, 0));
        Assert.False(watchdog.Tick(Playing, null));
    }
}
