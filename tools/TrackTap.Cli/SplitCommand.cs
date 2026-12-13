using TrackTap.Core.Capture;
using TrackTap.Core.Hosting;
using TrackTap.Core.Library;
using TrackTap.Core.Segmenting;
using TrackTap.Core.Storage;
using TrackTap.TestAlbum;

namespace TrackTap.Cli;

/// <summary>
/// Cuts a recorded session (monitor.jsonl + chunks) into songs offline, with the same interpreter and segmenter the
/// recorder runs live. With --manifest it also checks the cuts against the test album's real boundaries. With
/// --library it makes the MP3s, as the recorder does live, with the covers kept in the session.
/// </summary>
public static class SplitCommand
{
    public static int Run(Args a)
    {
        string dir = a.Require("session");
        if (File.Exists(Path.Combine(dir, "session", SessionManifest.FileName))) dir = Path.Combine(dir, "session");
        string outDir = a.Get("out-dir") ?? Path.Combine(dir, "split");
        bool writeWav = a.Flag("wav");
        var log = new Tee(Path.Combine(outDir, "split.log.txt"));

        IAudioSource audio = new SessionAudioSource(dir);
        try
        {
            var packets = SessionReplay.ReadPackets(dir);
            var events = SessionReplay.ReadMonitorEvents(dir);
            // --no-track-names replays the session as if the app had named no track, so its sound is cut at silences.
            if (a.Flag("no-track-names")) events = [];
            var losses = SessionReplay.FindLosses(audio, packets);
            log.Line($"Splitting session {dir}: {packets.Count} packets " +
                     $"({audio.EndFrame / (double)CaptureFormat.SampleRate:F1} s), {events.Count} monitor events, {losses.Count} audible loss(es)");

            var (segments, notes) = SessionReplay.Cut(audio, packets, events, losses);
            foreach (string note in notes) log.Line($"  note: {note}");

            if (Directory.Exists(outDir) && File.Exists(Path.Combine(outDir, SegmentRecord.FileName)))
                File.Delete(Path.Combine(outDir, SegmentRecord.FileName));
            var writer = new SegmentWavWriter(outDir);
            long origin = packets.Count > 0 ? packets[0].QpcPositionHns : 0;
            log.Line();
            foreach (var s in segments)
            {
                PrintSegment(s, origin, log);
                if (writeWav) writer.Write(s, audio);
                else File.AppendAllText(Path.Combine(Directory.CreateDirectory(outDir).FullName, SegmentRecord.FileName), SegmentRecord.From(s).ToJson() + "\n");
            }

            if (a.Get("library") is not null)
            {
                log.Line();
                if (!Export(a, dir, outDir, segments, log)) return 1;
            }

            if (a.Get("manifest") is { } manifestPath)
            {
                log.Line();
                return CheckCuts(audio, segments, AlbumManifest.Load(manifestPath), log) ? 0 : 1;
            }
            return 0;
        }
        finally
        {
            (audio as IDisposable)?.Dispose();
        }
    }

    /// <summary>Makes the MP3s of the segments, with the session's covers, and lists them in songs.jsonl.</summary>
    private static bool Export(Args a, string dir, string outDir, List<Segment> segments, Tee log)
    {
        string songsPath = Path.Combine(outDir, SongRecord.FileName);
        if (File.Exists(songsPath)) File.Delete(songsPath);
        // Recordings without a track are named after the app that was recorded, and dated by the session's clock.
        var manifest = SessionManifest.Load(Path.Combine(dir, SessionManifest.FileName));
        var export = ExportArgs.From(a, Path.Combine(outDir, "library"), songsPath, SessionRecovery.UntitledName(manifest), manifest.TimeOf);
        using var lookup = export.LookupOptions is { } lookupOptions ? new TrackTap.Core.Metadata.ITunesLookup(lookupOptions) : null;
        var covers = SessionCovers.Load(dir);
        log.Line($"Songs: {export.Description}; {covers.Count} cover(s) in the session.");
        using var exporter = new SongExporter(export.Options with { Lookup = lookup }, () => new SessionAudioSource(dir));
        exporter.Exported += (_, r) => log.Line($"  {ExportArgs.Describe(r)}");
        foreach (var s in segments) exporter.Enqueue(s, s.Track is { } track ? covers.For(track.Key) : null);
        var results = exporter.Complete();
        log.Line();
        ExportArgs.Summarize(results, log);
        log.Line($"  garbage collections    {Format.GcLine()}");
        log.Line($"  songs.jsonl            {songsPath}");
        return results.All(r => r.Outcome != ExportOutcome.Failed);
    }

    public static void PrintSegment(Segment s, long originHns, Tee log)
    {
        double start = s.FirstFrame / (double)CaptureFormat.SampleRate, end = s.LastFrame / (double)CaptureFormat.SampleRate;
        string duration = s.DurationSeconds is { } d ? $"{d:F0} s" : "?";
        string issues = s.Issues == SegmentIssues.None ? "" : $" [{s.Issues}]";
        string parts = s.Parts.Count > 1 ? $", {s.Parts.Count} parts" : "";
        log.Line($"  #{s.Number,-3} {s.Track?.ToString() ?? "(no track)",-60} {s.Status,-10} {s.Seconds,7:F2} s of {duration,-6} " +
                 $"@ {start,8:F3}..{end,8:F3} s{parts}{issues}");
    }

    private static bool CheckCuts(IAudioSource audio, List<Segment> segments, AlbumManifest manifest, Tee log)
    {
        var results = CutChecker.Check(audio, segments, manifest);
        log.Line("Cuts against the test album's boundaries (positive = the cut is late):");
        bool pass = true;
        int measured = 0, unmeasured = 0;
        foreach (var r in results.Where(r => r.Track is not null))
        {
            string start = r.StartErrorMs is { } se ? $"{se,7:F1} ms ({r.StartMethod})" : "  no tone edge";
            string end = r.EndErrorMs is { } ee ? $"{ee,7:F1} ms ({r.EndMethod})" : "  no tone edge";
            bool ok = true;
            if (r.Segment.Status == SegmentStatus.Complete)
            {
                // A Repeat One loop of one tone has no tone edge at its boundary, so it can't be measured this way.
                foreach (double? error in new[] { r.StartErrorMs, r.EndErrorMs })
                {
                    if (error is { } e) { measured++; ok &= Math.Abs(e) <= 50; }
                    else unmeasured++;
                }
            }
            pass &= ok;
            log.Line($"  #{r.Segment.Number,-3} track {r.Track!.Id} {r.Track.Title,-14} {r.Segment.Status,-10} start {start,-30} end {end,-30} {(ok ? "" : "OVER 50 ms")}");
        }
        log.Line(pass ? $"  PASS: every measurable cut of a complete song is within ±50 ms ({measured} cuts; {unmeasured} not measurable)" : "  FAIL");
        return pass;
    }
}
