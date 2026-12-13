using TrackTap.Core.Capture;
using TrackTap.Core.Segmenting;
using TrackTap.TestAlbum;

namespace TrackTap.Cli;

/// <summary>How far one song's cuts are from the test album's real boundaries.</summary>
public sealed record CutResult(Segment Segment, ManifestTrack? Track, long? TrueStart, long? TrueEnd, string StartMethod, string EndMethod)
{
    public double? StartErrorMs => TrueStart is { } t ? (Segment.FirstFrame - t) * 1000.0 / CaptureFormat.SampleRate : null;

    public double? EndErrorMs => TrueEnd is { } t ? (Segment.LastFrame - t) * 1000.0 / CaptureFormat.SampleRate : null;
}

/// <summary>
/// Finds where each test-album track really starts and ends in a recording, from its tones (Goertzel), and
/// compares that with the segmenter's cuts.
/// </summary>
public static class CutChecker
{
    private const int Rate = CaptureFormat.SampleRate;

    public static List<CutResult> Check(IAudioSource audio, IReadOnlyList<Segment> segments, AlbumManifest manifest)
    {
        var results = new List<CutResult>();
        ManifestTrack? previous = null;
        long? previousTrueEnd = null;
        foreach (var segment in segments)
        {
            var track = Match(manifest, segment);
            if (track is null)
            {
                results.Add(new CutResult(segment, null, null, null, "", ""));
                previous = null;
                previousTrueEnd = null;
                continue;
            }

            long? trueStart = null;
            string startMethod = "";
            if (track.Signature == "tone" && track.ToneHz is { } hz)
            {
                trueStart = ToneCrossing(audio, segment.FirstFrame, hz, rising: true, Window(hz, previous?.ToneHz));
                startMethod = $"{hz:F0} Hz rises";
            }
            else if (previous is { Signature: "tone", ToneHz: { } previousHz })
            {
                trueStart = ToneCrossing(audio, segment.FirstFrame, previousHz, rising: false, Window(previousHz, null));
                startMethod = $"{previousHz:F0} Hz falls";
            }
            else if (previousTrueEnd is { } end && Math.Abs(end - segment.FirstFrame) < Rate / 2)
            {
                trueStart = end;
                startMethod = "previous end";
            }

            long? trueEnd = null;
            string endMethod = "";
            if (track is { Signature: "tone", ToneHz: { } ownHz, SilenceFrames: 0 })
            {
                trueEnd = ToneCrossing(audio, segment.LastFrame, ownHz, rising: false, Window(ownHz, null));
                endMethod = $"{ownHz:F0} Hz falls";
            }
            if (trueEnd is null && trueStart is { } start)
            {
                trueEnd = start + track.Frames;
                endMethod = "start + length";
            }

            results.Add(new CutResult(segment, track, trueStart, trueEnd, startMethod, endMethod));
            previous = track;
            previousTrueEnd = trueEnd;
        }
        return results;
    }

    /// <summary>The manifest track a segment is. Two test tracks share a title, so the album decides.</summary>
    private static ManifestTrack? Match(AlbumManifest manifest, Segment segment)
    {
        if (segment.Track is not { } info) return null;
        var candidates = manifest.Tracks.Where(t => t.Title == info.Title).ToList();
        return candidates.FirstOrDefault(t => t.Album == info.Album) ?? (candidates.Count == 1 ? candidates[0] : null);
    }

    /// <summary>A 10 ms window, or 20 ms when the neighbouring tone is within 200 Hz.</summary>
    private static int Window(double hz, double? neighbourHz) =>
        neighbourHz is { } other && Math.Abs(hz - other) < 200 ? Rate / 50 : Rate / 100;

    /// <summary>Within ±0.5 s of <paramref name="center"/>, the frame where the tone crosses half its peak level.</summary>
    private static long? ToneCrossing(IAudioSource audio, long center, double hz, bool rising, int window)
    {
        const int Search = Rate / 2, Step = 11;
        long from = Math.Max(0, center - Search - window);
        var x = Mono(audio, from, center + Search + window);
        var points = new List<(long Frame, double Amp)>();
        for (long f = center - Search; f < center + Search; f += Step)
            points.Add((f, Amplitude(x, f - window / 2 - from, window, hz)));
        double full = points.Max(p => p.Amp);
        if (full < 0.01) return null;
        if (rising)
        {
            for (int i = 1; i < points.Count; i++)
                if (points[i - 1].Amp < full / 2 && points[i].Amp >= full / 2) return points[i].Frame;
        }
        else
        {
            for (int i = points.Count - 1; i > 0; i--)
                if (points[i].Amp < full / 2 && points[i - 1].Amp >= full / 2) return points[i].Frame;
        }
        return null;
    }

    private static float[] Mono(IAudioSource audio, long from, long to)
    {
        int n = (int)Math.Max(0, to - from);
        var stereo = new short[n * CaptureFormat.Channels];
        int got = audio.Read(from, stereo);
        var mono = new float[n];
        for (int i = 0; i < got; i++) mono[i] = (stereo[2 * i] + stereo[2 * i + 1]) / 65536f;
        return mono;
    }

    /// <summary>Amplitude (full scale 1.0) of a sine at <paramref name="hz"/> in x[start..start+length), by Goertzel.</summary>
    private static double Amplitude(float[] x, long start, int length, double hz)
    {
        double k = 2 * Math.Cos(2 * Math.PI * hz / Rate), s1 = 0, s2 = 0;
        long a = Math.Max(0, start), b = Math.Min(x.Length, start + length);
        for (long i = a; i < b; i++)
        {
            double s0 = x[i] + k * s1 - s2;
            s2 = s1;
            s1 = s0;
        }
        double power = s1 * s1 + s2 * s2 - k * s1 * s2;
        return 2 * Math.Sqrt(Math.Max(power, 0)) / length;
    }
}
