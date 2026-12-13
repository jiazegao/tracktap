namespace TrackTap.Core.Capture;

/// <summary>Peak and RMS of each channel over a short block, linear (1.0 = full scale).</summary>
/// <param name="Hns">QPC time (100 ns) when the block's last packet arrived.</param>
public readonly record struct LevelReading(float PeakLeft, float PeakRight, float RmsLeft, float RmsRight, long Hns)
{
    public static double ToDb(double linear) => linear <= 0 ? double.NegativeInfinity : 20 * Math.Log10(linear);

    public double PeakDb => ToDb(Math.Max(PeakLeft, PeakRight));

    public double RmsDb => ToDb(Math.Max(RmsLeft, RmsRight));
}

/// <summary>Accumulates interleaved 16-bit stereo samples and gives peak and RMS per channel.</summary>
public sealed class LevelMeter
{
    private int _peakLeft;
    private int _peakRight;
    private double _sumLeft;
    private double _sumRight;
    private long _frames;

    /// <summary>Frames added since the last <see cref="Take"/>.</summary>
    public long Frames => _frames;

    /// <summary>Adds interleaved stereo samples.</summary>
    /// <returns>The peak magnitude of these samples over both channels (0–32768).</returns>
    public int Add(ReadOnlySpan<short> samples)
    {
        int peakLeft = 0, peakRight = 0;
        double sumLeft = 0, sumRight = 0;
        int i = 0;
        for (; i + 1 < samples.Length; i += 2)
        {
            int left = samples[i];
            int right = samples[i + 1];
            int absLeft = left < 0 ? -left : left;
            int absRight = right < 0 ? -right : right;
            if (absLeft > peakLeft) peakLeft = absLeft;
            if (absRight > peakRight) peakRight = absRight;
            sumLeft += left * left;
            sumRight += right * right;
        }
        if (peakLeft > _peakLeft) _peakLeft = peakLeft;
        if (peakRight > _peakRight) _peakRight = peakRight;
        _sumLeft += sumLeft;
        _sumRight += sumRight;
        _frames += i / 2;
        return Math.Max(peakLeft, peakRight);
    }

    /// <summary>Returns the levels since the last call and starts a new block.</summary>
    public LevelReading Take(long hns)
    {
        const double FullScale = 32768.0;
        var reading = _frames == 0
            ? new LevelReading(0, 0, 0, 0, hns)
            : new LevelReading(
                (float)(_peakLeft / FullScale),
                (float)(_peakRight / FullScale),
                (float)(Math.Sqrt(_sumLeft / _frames) / FullScale),
                (float)(Math.Sqrt(_sumRight / _frames) / FullScale),
                hns);
        _peakLeft = _peakRight = 0;
        _sumLeft = _sumRight = 0;
        _frames = 0;
        return reading;
    }
}
