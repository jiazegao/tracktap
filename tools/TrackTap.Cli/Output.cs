using System.Globalization;
using TrackTap.Core.Capture;
using TrackTap.Core.Storage;

namespace TrackTap.Cli;

/// <summary>Writes lines to the console and, optionally, to a log file.</summary>
public sealed class Tee : IDisposable
{
    private readonly StreamWriter? _file;
    private readonly object _lock = new();

    public Tee(string? path)
    {
        if (path is null) return;
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(path))!);
        _file = new StreamWriter(path, append: false, new System.Text.UTF8Encoding(false)) { AutoFlush = true };
    }

    public void Line(string text = "")
    {
        lock (_lock)
        {
            Console.WriteLine(text);
            _file?.WriteLine(text);
        }
    }

    public void Dispose() => _file?.Dispose();
}

public static class Format
{
    public static string Db(double linear) =>
        linear <= 0 ? "-inf" : (20 * Math.Log10(linear)).ToString("F1", CultureInfo.InvariantCulture);

    public static string Duration(double seconds)
    {
        var t = TimeSpan.FromSeconds(seconds);
        return t.TotalHours >= 1 ? $"{(int)t.TotalHours}:{t.Minutes:D2}:{t.Seconds:D2}" : $"{t.Minutes}:{t.Seconds:D2}";
    }

    /// <summary>
    /// This process's garbage collections so far. Every collection briefly suspends all managed threads, the
    /// capture thread included, so they eat into the 30–40 ms Windows keeps for a late reader.
    /// </summary>
    public static string GcLine()
    {
        var info = GC.GetGCMemoryInfo(GCKind.Any);
        return $"gen0 {GC.CollectionCount(0)}, gen1 {GC.CollectionCount(1)}, gen2 {GC.CollectionCount(2)}; " +
               $"{GC.GetTotalAllocatedBytes() / 1e6:F1} MB allocated; {GC.GetTotalPauseDuration().TotalMilliseconds:F1} ms paused in all; " +
               $"heap {info.HeapSizeBytes / 1e6:F1} MB; latency mode {System.Runtime.GCSettings.LatencyMode}";
    }

    public static void Summary(SessionManifest m, Tee log)
    {
        var t = m.Totals;
        double wall = m.StoppedHns is { } stop ? (stop - m.StartedHns) / 1e7 : 0;
        log.Line("Session summary");
        log.Line($"  complete               {(m.Complete ? "yes" : "NO")}");
        log.Line($"  wall time              {wall:F1} s");
        log.Line($"  audio                  {m.Frames} frames ({m.Frames / (double)CaptureFormat.SampleRate:F3} s) in {m.Packets} packets");
        log.Line($"  streams                {m.Streams.Count}");
        foreach (var s in m.Streams)
        {
            log.Line($"    #{s.Stream}: {s.ProcessName} PID {s.ProcessId}, frames {s.FirstFrame}..{s.FirstFrame + s.Frames} " +
                     $"({s.Frames / (double)CaptureFormat.SampleRate:F2} s), {s.Packets} packets, buffer {s.BufferFrames} frames, {s.ThreadInfo}, " +
                     $"longest wake-up gap {s.MaxWakeIntervalMs:F1} ms, stopped: {s.StopReason ?? "?"}{(s.StopDetail is null ? "" : $" ({s.StopDetail})")}");
        }
        log.Line($"  chunks                 {m.Chunks.Count} ({string.Join(", ", m.Chunks.Select(c => $"{c.WavFile} {c.Frames / (double)CaptureFormat.SampleRate:F1} s"))})");
        log.Line($"  audible audio lost     {t.AudibleLosses} ({t.AudibleLossMs:F1} ms)");
        log.Line($"  benign timestamp jumps {t.BenignJumps} (normal when the target's stream starts or stops)");
        log.Line($"  backward jumps         {t.BackwardJumps}");
        log.Line($"  DATA_DISCONTINUITY     {t.DiscontinuityFlags} (not counting each stream's first packet)");
        log.Line($"  SILENT-flagged packets {t.SilentFlagPackets}");
        log.Line($"  timestamp errors       {t.TimestampErrors}; packets without a stamp {t.PacketsWithoutTimestamp}");
        log.Line($"  delivery delay         {t.DeliveryDelayMinMs:F1} / {t.DeliveryDelayMeanMs:F1} / {t.DeliveryDelayMaxMs:F1} ms (min/mean/max); " +
                 $"{t.LatePackets} packets later than {CaptureTotals.LatePacketMs} ms");
        foreach (string w in m.Warnings) log.Line($"  warning                {w}");
        foreach (string e in m.Errors) log.Line($"  error                  {e}");
    }
}
