using System.Diagnostics;
using TrackTap.Core.Locator;

namespace TrackTap.Cli;

/// <summary>
/// Shows what the engine's locator sees: candidate processes, their audio sessions and the target it would choose.
/// With --repeat it scans many times and reports the time per scan and any growth in handles, to catch leaks.
/// </summary>
public static class LocateCommand
{
    public static int Run(Args a)
    {
        string process = a.Require("process");
        int repeat = Math.Max(1, a.GetInt("repeat", 1));
        using var scanner = new SystemTargetScanner(process);
        var log = new Tee(null);

        var scan = scanner.Scan(); // the first scan also creates the device enumerator
        Print(scan, log);
        if (repeat == 1) return 0;

        using var self = Process.GetCurrentProcess();
        self.Refresh();
        int handlesBefore = self.HandleCount;
        long allocatedBefore = GC.GetAllocatedBytesForCurrentThread();
        var clock = Stopwatch.StartNew();
        for (int i = 0; i < repeat; i++) scanner.Scan();
        double msPerScan = clock.Elapsed.TotalMilliseconds / repeat;
        double kbPerScan = (GC.GetAllocatedBytesForCurrentThread() - allocatedBefore) / 1024.0 / repeat;
        self.Refresh();
        int handlesAfter = self.HandleCount;
        GC.Collect();
        GC.WaitForPendingFinalizers();
        GC.Collect();
        self.Refresh();
        int handlesAfterGc = self.HandleCount;
        log.Line();
        log.Line($"{repeat} scans: {msPerScan:F2} ms and {kbPerScan:F1} KB allocated each; handles {handlesBefore} -> {handlesAfter} " +
                 $"({(handlesAfter - handlesBefore) / (double)repeat:+0.00;-0.00;0.00} per scan), {handlesAfterGc} after a full GC");
        return 0;
    }

    private static void Print(TargetScan scan, Tee log)
    {
        if (scan.Candidates.Count == 0)
        {
            log.Line("No candidate process is running.");
            return;
        }
        var chosen = TargetSelector.Choose(scan, null);
        foreach (var candidate in scan.Candidates)
        {
            log.Line($"{candidate.ProcessName} PID {candidate.ProcessId}, started {candidate.StartTimeUtc?.ToLocalTime():yyyy-MM-dd HH:mm:ss}" +
                     $"{(candidate == chosen ? "  <- target" : "")}");
            foreach (var s in scan.Sessions.Where(s => s.ProcessId == candidate.ProcessId))
                log.Line($"  {s.State,-8} on {s.DeviceName} ({s.DeviceFormat?.ToString() ?? "format unknown"}): volume {s.Volume * 100:F0}%{(s.Muted ? " (muted)" : "")}, meter {Format.Db(s.MeterPeak)} dBFS");
        }
    }
}
