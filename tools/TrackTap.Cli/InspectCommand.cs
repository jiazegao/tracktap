using System.Globalization;
using TrackTap.Core.Capture;
using TrackTap.Core.Storage;

namespace TrackTap.Cli;

/// <summary>Shows a session's streams, chunks and totals, and re-checks its packet stamps from the files.</summary>
public static class InspectCommand
{
    private static readonly HashSet<string> InterestingEvents =
        ["session-started", "target-found", "target-lost", "stream-started", "stream-stopped", "stream-start-failed",
         "timestamp-jump", "discontinuity-flag", "warning", "error", "session-stopped"];

    public static int Run(Args a)
    {
        string dir = a.Require("session");
        if (File.Exists(Path.Combine(dir, "session", SessionManifest.FileName))) dir = Path.Combine(dir, "session");
        var log = new Tee(null);

        string manifestPath = Path.Combine(dir, SessionManifest.FileName);
        SessionManifest? manifest = null;
        if (File.Exists(manifestPath))
        {
            manifest = SessionManifest.Load(manifestPath);
            if (!manifest.Complete) log.Line("session.json: the session didn't stop cleanly, so its totals are missing; the files are checked below.");
            Format.Summary(manifest, log);
            log.Line();
        }

        string eventsPath = Path.Combine(dir, SessionEventLog.FileName);
        if (File.Exists(eventsPath))
        {
            log.Line("Events");
            foreach (var e in SessionEventLog.ReadAll(eventsPath))
            {
                string type = e["type"]?.GetValue<string>() ?? "";
                if (!InterestingEvents.Contains(type)) continue;
                var fields = e.Where(p => p.Key is not ("t" or "utc" or "type")).Select(p => $"{p.Key}={p.Value?.ToJsonString()}");
                log.Line($"  {e["utc"]?.GetValue<string>(),-33} {type,-20} {string.Join(" ", fields)}");
            }
            log.Line();
        }

        using var reader = RecordingReader.Open(dir);
        log.Line($"Files: {reader.Chunks.Count} chunk(s), frames {reader.FirstFrame}..{reader.EndFrame} ({(reader.EndFrame - reader.FirstFrame) / (double)CaptureFormat.SampleRate:F3} s)");
        foreach (var chunk in reader.Chunks)
            log.Line($"  {Path.GetFileName(chunk.WavPath)}: frames {chunk.FirstFrame}..{chunk.EndFrame}");

        // Re-run the live checks from the files: contiguity of the index, and lost audio from the stamps.
        StreamWriter? csv = a.Get("csv") is { } csvPath ? new StreamWriter(csvPath, false, new System.Text.UTF8Encoding(false)) : null;
        csv?.WriteLine("session_frame,frames,flags,stream,qpc_position_hns,received_hns,device_position,peak");
        var gaps = new GapDetector();
        var buffer = new short[4096 * CaptureFormat.Channels];
        long packets = 0, expectedFrame = reader.FirstFrame, holes = 0;
        int benign = 0, audible = 0, backward = 0;
        double audibleMs = 0;
        // Delivery delay: how long each packet waited between its QPC stamp and GetBuffer. Windows drops audio
        // that waits 30-40 ms, so this is the capture thread's margin.
        double[] delayEdges = [12, 15, 20, 25, 30];
        var delayCounts = new long[delayEdges.Length + 1];
        var worst = new List<(double DelayMs, PacketRecord Record)>();
        foreach (var record in reader.ReadPackets())
        {
            packets++;
            if (record.HasTimestamp)
            {
                double delayMs = (record.ReceivedHns - record.QpcPositionHns) / 1e4;
                int bucket = 0;
                while (bucket < delayEdges.Length && delayMs >= delayEdges[bucket]) bucket++;
                delayCounts[bucket]++;
                if (worst.Count < 5 || delayMs > worst[^1].DelayMs)
                {
                    worst.Add((delayMs, record));
                    worst.Sort((x, y) => y.DelayMs.CompareTo(x.DelayMs));
                    if (worst.Count > 5) worst.RemoveAt(5);
                }
            }
            if (record.SessionFrame != expectedFrame) holes++;
            expectedFrame = record.EndFrame;
            int n = Math.Min(record.Frames, 4096);
            int got = reader.Read(record.SessionFrame, buffer.AsSpan(0, n * CaptureFormat.Channels));
            int peak = 0;
            for (int i = 0; i < got * CaptureFormat.Channels; i++) peak = Math.Max(peak, Math.Abs((int)buffer[i]));
            var packet = new CapturePacket(record.Stream, 0, 0, record.Frames, record.Flags, record.DevicePosition, record.QpcPositionHns, record.ReceivedHns);
            if (gaps.Next(packet, record.SessionFrame, peak) is { } jump)
            {
                switch (jump.Kind)
                {
                    case JumpKind.Benign: benign++; break;
                    case JumpKind.AudibleLoss: audible++; audibleMs += jump.JumpMs; break;
                    default: backward++; break;
                }
                log.Line($"  jump {jump.JumpMs:+0.000;-0.000} ms ({jump.Kind}) before frame {jump.SessionFrame}, stream {record.Stream}");
            }
            csv?.WriteLine(string.Join(",",
                record.SessionFrame.ToString(CultureInfo.InvariantCulture), record.Frames.ToString(CultureInfo.InvariantCulture),
                ((int)record.Flags).ToString(CultureInfo.InvariantCulture), record.Stream.ToString(CultureInfo.InvariantCulture),
                record.QpcPositionHns.ToString(CultureInfo.InvariantCulture), record.ReceivedHns.ToString(CultureInfo.InvariantCulture),
                record.DevicePosition.ToString(CultureInfo.InvariantCulture), peak.ToString(CultureInfo.InvariantCulture)));
        }
        csv?.Dispose();
        log.Line($"Index: {packets} packets; {(expectedFrame == reader.EndFrame ? "covers" : "DOES NOT cover")} the audio files; {holes} hole(s)");
        log.Line($"Re-checked stamps: {audible} audible loss(es) ({audibleMs:F1} ms), {benign} benign jump(s), {backward} backward");

        string Edge(int i) => i == 0 ? $"< {delayEdges[0]} ms" : i == delayEdges.Length ? $">= {delayEdges[^1]} ms" : $"{delayEdges[i - 1]}-{delayEdges[i]} ms";
        log.Line("Delivery delay (QPC stamp to GetBuffer): " + string.Join(", ", delayCounts.Select((n, i) => $"{Edge(i)}: {n}")));
        foreach (var (delayMs, record) in worst)
        {
            string when = manifest is null ? "" :
                $" at {(manifest.StartedUtc + TimeSpan.FromTicks(record.ReceivedHns - manifest.StartedHns)).ToLocalTime():HH:mm:ss.fff}";
            log.Line($"  {delayMs:F1} ms: packet at frame {record.SessionFrame} ({record.SessionFrame / (double)CaptureFormat.SampleRate:F1} s){when}");
        }
        return holes == 0 && audible == 0 && expectedFrame == reader.EndFrame ? 0 : 1;
    }
}
