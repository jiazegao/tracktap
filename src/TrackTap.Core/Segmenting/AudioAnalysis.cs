using TrackTap.Core.Capture;

namespace TrackTap.Core.Segmenting;

/// <summary>Captured audio by session frame: interleaved 16-bit stereo.</summary>
public interface IAudioSource
{
    /// <summary>The first frame that can't be read yet.</summary>
    long EndFrame { get; }

    /// <summary>Reads frames from <paramref name="frame"/>; returns how many were read.</summary>
    int Read(long frame, Span<short> dest);
}

/// <summary>Interleaved stereo samples in memory, starting at session frame <paramref name="firstFrame"/>.</summary>
public sealed class MemoryAudioSource(short[] samples, long firstFrame = 0) : IAudioSource
{
    public long EndFrame => firstFrame + samples.Length / CaptureFormat.Channels;

    public int Read(long frame, Span<short> dest)
    {
        long offset = (frame - firstFrame) * CaptureFormat.Channels;
        if (offset < 0 || offset >= samples.Length) return 0;
        int n = (int)Math.Min(dest.Length, samples.Length - offset);
        samples.AsSpan((int)offset, n).CopyTo(dest);
        return n / CaptureFormat.Channels;
    }
}

/// <summary>
/// A stretch of audio loaded into memory for the cut rules: per-frame magnitude (the larger channel) and prefix
/// sums, so "is this window all quiet?" and "how loud is this window?" are O(1).
/// </summary>
public sealed class AudioWindow
{
    private readonly int[] _magnitude;
    private readonly double[] _sumSquares;
    private readonly Dictionary<int, int[]> _aboveCounts = [];

    private AudioWindow(long start, int[] magnitude, double[] sumSquares)
    {
        Start = start;
        _magnitude = magnitude;
        _sumSquares = sumSquares;
    }

    /// <summary>Session frame of the first loaded frame.</summary>
    public long Start { get; }

    public long End => Start + _magnitude.Length;

    /// <summary>Loads [from, to), clamped to the audio that exists.</summary>
    public static AudioWindow Load(IAudioSource audio, long from, long to)
    {
        from = Math.Max(0, from);
        to = Math.Max(from, Math.Min(to, audio.EndFrame));
        int length = (int)(to - from);
        var magnitude = new int[length];
        var sumSquares = new double[length + 1];
        var buffer = new short[8192 * CaptureFormat.Channels];
        int done = 0;
        while (done < length)
        {
            int want = Math.Min(8192, length - done);
            int got = audio.Read(from + done, buffer.AsSpan(0, want * CaptureFormat.Channels));
            if (got == 0) break;
            for (int i = 0; i < got; i++)
            {
                int left = buffer[2 * i], right = buffer[2 * i + 1];
                int m = Math.Max(left < 0 ? -left : left, right < 0 ? -right : right);
                magnitude[done + i] = m;
                sumSquares[done + i + 1] = sumSquares[done + i] + (left * (double)left + right * (double)right) / 2;
            }
            done += got;
        }
        if (done < length)
        {
            Array.Resize(ref magnitude, done);
            Array.Resize(ref sumSquares, done + 1);
        }
        return new AudioWindow(from, magnitude, sumSquares);
    }

    /// <summary>True if every frame in [from, to) is at most <paramref name="threshold"/>. Frames outside the window count as not quiet.</summary>
    public bool AllAtMost(long from, long to, int threshold)
    {
        if (from < Start || to > End || from >= to) return false;
        var counts = Counts(threshold);
        return counts[to - Start] - counts[from - Start] == 0;
    }

    /// <summary>True if some frame in [from, to) is above <paramref name="threshold"/>.</summary>
    public bool AnyAbove(long from, long to, int threshold)
    {
        from = Math.Max(from, Start);
        to = Math.Min(to, End);
        if (from >= to) return false;
        var counts = Counts(threshold);
        return counts[to - Start] - counts[from - Start] > 0;
    }

    /// <summary>The first frame in [from, to) above <paramref name="threshold"/>.</summary>
    public long? FirstAbove(long from, long to, int threshold)
    {
        from = Math.Max(from, Start);
        to = Math.Min(to, End);
        for (long f = from; f < to; f++)
            if (_magnitude[f - Start] > threshold) return f;
        return null;
    }

    public int Peak(long from, long to)
    {
        from = Math.Max(from, Start);
        to = Math.Min(to, End);
        int peak = 0;
        for (long f = from; f < to; f++) peak = Math.Max(peak, _magnitude[f - Start]);
        return peak;
    }

    /// <summary>Mean square of the samples in [from, to) (full scale 32768² for a full-scale square wave).</summary>
    public double MeanSquare(long from, long to)
    {
        from = Math.Max(from, Start);
        to = Math.Min(to, End);
        return from >= to ? 0 : (_sumSquares[to - Start] - _sumSquares[from - Start]) / (to - from);
    }

    private int[] Counts(int threshold)
    {
        if (_aboveCounts.TryGetValue(threshold, out var counts)) return counts;
        counts = new int[_magnitude.Length + 1];
        for (int i = 0; i < _magnitude.Length; i++) counts[i + 1] = counts[i] + (_magnitude[i] > threshold ? 1 : 0);
        _aboveCounts[threshold] = counts;
        return counts;
    }
}

public static class AudioScan
{
    /// <summary>The first frame in [from, to) above <paramref name="threshold"/>, reading in blocks and stopping early.</summary>
    public static long? FirstAbove(IAudioSource audio, long from, long to, int threshold)
    {
        to = Math.Min(to, audio.EndFrame);
        var buffer = new short[16384 * CaptureFormat.Channels];
        for (long f = Math.Max(0, from); f < to;)
        {
            int want = (int)Math.Min(16384, to - f);
            int got = audio.Read(f, buffer.AsSpan(0, want * CaptureFormat.Channels));
            if (got == 0) break;
            for (int i = 0; i < got * CaptureFormat.Channels; i++)
            {
                int s = buffer[i];
                if (s > threshold || s < -threshold) return f + i / CaptureFormat.Channels;
            }
            f += got;
        }
        return null;
    }
}
