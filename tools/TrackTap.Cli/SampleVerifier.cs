using TrackTap.Core.Capture;
using TrackTap.Core.Storage;

namespace TrackTap.Cli;

/// <summary>WAV files played back to back, read by frame as one sequence.</summary>
public sealed class SourceSequence : IDisposable
{
    private readonly List<(WavInfo Info, long Start)> _parts = [];
    private readonly Dictionary<int, FileStream> _open = [];

    public SourceSequence(IEnumerable<string> files)
    {
        long start = 0;
        foreach (string file in files)
        {
            var info = WavFile.Read(file);
            if (!info.IsCaptureFormat) throw new InvalidDataException($"{file} isn't 44.1 kHz 16-bit stereo PCM.");
            _parts.Add((info, start));
            start += info.Frames;
        }
        Frames = start;
    }

    public long Frames { get; }

    public int Read(long frame, Span<short> dest)
    {
        int wanted = dest.Length / CaptureFormat.Channels;
        int done = 0;
        for (int p = 0; p < _parts.Count && done < wanted; p++)
        {
            var (info, start) = _parts[p];
            long at = frame + done;
            if (at < start || at >= start + info.Frames) continue;
            int n = (int)Math.Min(wanted - done, start + info.Frames - at);
            if (!_open.TryGetValue(p, out var stream))
                _open[p] = stream = new FileStream(info.Path, FileMode.Open, FileAccess.Read, FileShare.Read, 64 * 1024);
            stream.Position = info.DataOffset + (at - start) * CaptureFormat.BlockAlign;
            var bytes = System.Runtime.InteropServices.MemoryMarshal.AsBytes(dest.Slice(done * CaptureFormat.Channels, n * CaptureFormat.Channels));
            stream.ReadExactly(bytes);
            done += n;
        }
        return done;
    }

    public void Dispose()
    {
        foreach (var stream in _open.Values) stream.Dispose();
    }
}

public sealed class VerifyResult
{
    public bool Pass => Problems.Count == 0;

    /// <summary>Capture frame that holds the source's first frame.</summary>
    public long StartFrame { get; set; } = -1;

    public long ComparedFrames { get; set; }

    /// <summary>Samples by |captured − source|: 0, 1 and 2 LSB.</summary>
    public long[] Histogram { get; } = new long[SampleVerifier.Tolerance + 1];

    public List<string> Problems { get; } = [];

    /// <summary>Where the alignment moved: positive means frames were added to the capture, negative means lost.</summary>
    public List<(long SourceFrame, long Frames)> Shifts { get; } = [];

    public int LeadPeak { get; set; }

    public int TailPeak { get; set; }

    public void Print(Tee log, string indent = "  ")
    {
        long samples = Histogram.Sum();
        string Pct(long n) => samples == 0 ? "-" : $"{100.0 * n / samples:F2}%";
        log.Line($"{indent}source found at capture frame {StartFrame}; {ComparedFrames} frames compared");
        log.Line($"{indent}|captured - source|: 0 LSB {Pct(Histogram[0])}, 1 LSB {Pct(Histogram[1])}, 2 LSB {Pct(Histogram[2])}");
        log.Line($"{indent}peak before the source {LeadPeak} LSB, after it {TailPeak} LSB");
        foreach (var (frame, shift) in Shifts)
            log.Line($"{indent}alignment moved by {shift:+0;-0} frames at source frame {frame}");
        foreach (string problem in Problems) log.Line($"{indent}PROBLEM: {problem}");
        log.Line($"{indent}{(Pass ? "matches the source sample by sample" : "DOES NOT MATCH")}");
    }
}

/// <summary>
/// Compares a recording with the WAV files that were played, sample by sample. With the output device at
/// 44.1 kHz nothing resamples the audio, so only Windows' ±1 LSB dither should differ. A lost packet shows up as
/// frames missing at a known position, a player underrun as frames added.
/// </summary>
public static class SampleVerifier
{
    public const int Tolerance = 2;
    private const int Block = 1 << 16;
    private const int ResyncWindow = CaptureFormat.SampleRate / 2;
    private const int ResyncMatch = 4096;
    private const int QuietPeak = 4;

    public static VerifyResult Verify(RecordingReader capture, long rangeStart, long rangeEnd, SourceSequence source)
    {
        var r = new VerifyResult();
        var first = new short[CaptureFormat.Channels];
        source.Read(0, first);
        int click = first[0];
        if (Math.Abs(click) < 10000)
        {
            r.Problems.Add("the source doesn't start with a click (test-album tracks do), so it can't be aligned");
            return r;
        }

        long start = FindFirst(capture, rangeStart, rangeEnd, s => Math.Sign(s) == Math.Sign(click) && Math.Abs(s) >= Math.Abs(click) / 2);
        if (start < 0)
        {
            r.Problems.Add("the source's first sample (a click) isn't in the capture");
            return r;
        }
        r.StartFrame = start;
        r.LeadPeak = Peak(capture, rangeStart, start);

        long shift = 0; // capture frame = start + shift + source frame
        long e = 0;
        var expected = new short[Block * CaptureFormat.Channels];
        var captured = new short[Block * CaptureFormat.Channels];
        while (e < source.Frames)
        {
            int n = (int)Math.Min(Block, source.Frames - e);
            source.Read(e, expected.AsSpan(0, n * CaptureFormat.Channels));
            long c = start + shift + e;
            int available = (int)Math.Clamp(rangeEnd - c, 0, n);
            int got = available == 0 ? 0 : capture.Read(c, captured.AsSpan(0, available * CaptureFormat.Channels));

            int mismatch = -1;
            for (int i = 0; i < got; i++)
            {
                int dl = Math.Abs(captured[2 * i] - expected[2 * i]);
                int dr = Math.Abs(captured[2 * i + 1] - expected[2 * i + 1]);
                if (dl > Tolerance || dr > Tolerance)
                {
                    mismatch = i;
                    break;
                }
                r.Histogram[dl]++;
                r.Histogram[dr]++;
            }

            if (mismatch < 0)
            {
                r.ComparedFrames += got;
                e += got;
                if (got < n)
                {
                    r.Problems.Add($"the capture ends {source.Frames - e} frames before the source does");
                    return r;
                }
                continue;
            }

            r.ComparedFrames += mismatch;
            e += mismatch;
            int? realigned = Resync(capture, source, start + shift + e, e, rangeEnd);
            if (realigned is not { } delta)
            {
                r.Problems.Add($"mismatch at source frame {e} (capture frame {start + shift + e}) with no realignment within ±{ResyncWindow} frames");
                return r;
            }
            if (delta == 0)
            {
                r.Problems.Add($"one frame differs by more than {Tolerance} LSB at source frame {e}");
                e++; // skip it; the alignment holds
                continue;
            }
            r.Shifts.Add((e, delta));
            if (delta < 0)
            {
                // Source frames e .. e-delta-1 never reached the capture; carry on after them.
                r.Problems.Add($"{-delta} frames ({-delta * 1000.0 / CaptureFormat.SampleRate:F1} ms) missing from the capture at source frame {e}");
                e -= delta;
            }
            else
            {
                r.Problems.Add($"{delta} frames ({delta * 1000.0 / CaptureFormat.SampleRate:F1} ms) added to the capture at source frame {e} (the player may have stalled)");
            }
            shift += delta;
        }

        r.TailPeak = Peak(capture, start + shift + source.Frames, rangeEnd);
        if (r.LeadPeak > QuietPeak) r.Problems.Add($"the capture isn't silent before the source starts (peak {r.LeadPeak} LSB)");
        if (r.TailPeak > QuietPeak) r.Problems.Add($"the capture isn't silent after the source ends (peak {r.TailPeak} LSB)");
        return r;
    }

    /// <summary>
    /// After a mismatch at source frame <paramref name="e"/> (capture frame <paramref name="c"/>), finds the
    /// smallest change of alignment under which the following frames match again: −k when k source frames are
    /// missing from the capture, +k when k frames were added to it, 0 when only that one frame differed.
    /// </summary>
    private static int? Resync(RecordingReader capture, SourceSequence source, long c, long e, long rangeEnd)
    {
        int m = (int)Math.Min(ResyncMatch, source.Frames - (e + 1));
        if (m <= 0) return 0;
        int span = ResyncWindow + m;

        // Source frames from e + 1 on, and capture frames from c + 1 on.
        var src = new short[span * CaptureFormat.Channels];
        int srcFrames = source.Read(e + 1, src.AsSpan(0, (int)Math.Min(span, source.Frames - (e + 1)) * CaptureFormat.Channels));
        var cap = new short[span * CaptureFormat.Channels];
        int capReadable = (int)Math.Clamp(rangeEnd - (c + 1), 0, span);
        int capFrames = capReadable == 0 ? 0 : capture.Read(c + 1, cap.AsSpan(0, capReadable * CaptureFormat.Channels));

        for (int k = 0; k <= ResyncWindow; k++)
        {
            // k source frames lost: source e+1+k lines up with capture c+1.
            if (Matches(cap, capFrames, 0, src, srcFrames, k, m)) return -k;
            // k frames added: source e+1 lines up with capture c+1+k.
            if (k > 0 && Matches(cap, capFrames, k, src, srcFrames, 0, m)) return k;
        }
        return null;
    }

    private static bool Matches(short[] cap, int capFrames, int capAt, short[] src, int srcFrames, int srcAt, int frames)
    {
        if (capAt + frames > capFrames || srcAt + frames > srcFrames) return false;
        int a = capAt * CaptureFormat.Channels;
        int b = srcAt * CaptureFormat.Channels;
        int count = frames * CaptureFormat.Channels;
        for (int i = 0; i < count; i++)
            if (Math.Abs(cap[a + i] - src[b + i]) > Tolerance) return false;
        return true;
    }

    private static long FindFirst(RecordingReader capture, long from, long to, Func<int, bool> match)
    {
        var buffer = new short[Block * CaptureFormat.Channels];
        for (long f = from; f < to; f += Block)
        {
            int n = (int)Math.Min(Block, to - f);
            int got = capture.Read(f, buffer.AsSpan(0, n * CaptureFormat.Channels));
            for (int i = 0; i < got; i++)
                if (match(buffer[2 * i])) return f + i;
            if (got < n) break;
        }
        return -1;
    }

    public static int Peak(RecordingReader capture, long from, long to)
    {
        var buffer = new short[Block * CaptureFormat.Channels];
        int peak = 0;
        for (long f = from; f < to; f += Block)
        {
            int n = (int)Math.Min(Block, to - f);
            int got = capture.Read(f, buffer.AsSpan(0, n * CaptureFormat.Channels));
            for (int i = 0; i < got * CaptureFormat.Channels; i++)
            {
                int abs = Math.Abs((int)buffer[i]);
                if (abs > peak) peak = abs;
            }
            if (got < n) break;
        }
        return peak;
    }
}
