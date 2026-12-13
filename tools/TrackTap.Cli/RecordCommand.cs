using System.Diagnostics;
using TrackTap.Core.Capture;
using TrackTap.Core.Hosting;
using TrackTap.Core.Locator;
using TrackTap.Core.Monitoring;
using TrackTap.Core.Recording;
using TrackTap.Core.Segmenting;
using TrackTap.Core.Storage;

namespace TrackTap.Cli;

/// <summary>
/// Records one app and cuts its sound into songs until Ctrl+C or a time limit. Each finished song becomes a tagged
/// MP3 in the library folder, written on a background queue, and a line of the session's songs.jsonl. --wav also
/// writes segment WAVs and covers to the session's segments folder. The app runs the same
/// <see cref="RecordingRun"/>; here the raw audio is kept unless --delete-audio is given.
/// </summary>
public static class RecordCommand
{
    public static int Run(Args a)
    {
        // The executable that owns the app's audio session; the apps command lists them.
        string process = a.Require("process");
        string name = a.Get("name") ?? SystemTargetScanner.NormalizeName(process);
        string trackNames = a.Get("track-names") ?? MediaSessionMatcher.Auto;
        double seconds = a.GetDouble("seconds", 0);
        double chunkMinutes = a.GetDouble("chunk-minutes", 10);
        int statusSeconds = Math.Max(1, a.GetInt("status-seconds", 10));
        bool verbose = a.Flag("verbose");
        // Another process can end the recording cleanly by creating this file (Ctrl+C can't reach a background run).
        string? stopFile = a.Get("stop-file");
        string dir = a.Get("out-dir") ?? Path.Combine("artifacts", "record", $"record-{DateTime.Now:yyyyMMdd-HHmmss}");

        Directory.CreateDirectory(dir);
        using var log = new Tee(Path.Combine(dir, "record.log.txt"));
        var stopNow = new ManualResetEventSlim();
        bool silentWhilePlaying = false;
        var clock = Stopwatch.StartNew();
        string Stamp() => Format.Duration(clock.Elapsed.TotalSeconds);

        var export = ExportArgs.From(a, Path.Combine(dir, "library"), logPath: null, untitledName: name);
        var space = DiskSpace.BeforeStart(dir, export.Options.LibraryDirectory);
        if (space.Verdict == SpaceVerdict.TooLow)
        {
            log.Line($"Not recording: {space.Message}");
            return 1;
        }
        if (space.Message is not null) log.Line($"Warning: {space.Message}");
        using var run = new RecordingRun(new RecordingRunOptions
        {
            SessionDirectory = Path.Combine(dir, "session"),
            Export = export.Options,
            Lookup = export.LookupOptions,
            KeepRawAudio = !a.Flag("delete-audio"),
            TargetProcessName = process,
            TargetDisplayName = name,
            TrackNames = trackNames,
            ChunkLength = TimeSpan.FromMinutes(chunkMinutes),
        });
        var recorder = run.Recorder;
        var session = run.Capture;
        session.StateChanged += (_, s) =>
        {
            log.Line($"[{Stamp()}] {s.State}{(s.Detail is null ? "" : $": {s.Detail}")}");
            // Writing failed or the disk is nearly full: the capture has stopped, so stop and save the songs.
            if (s.State == RecorderState.Faulted) stopNow.Set();
        };
        session.TargetChanged += (_, t) => log.Line(t is null
            ? $"[{Stamp()}] target: none"
            : $"[{Stamp()}] target: {t.ProcessName} PID {t.ProcessId}, session {t.Session?.State.ToString() ?? "none"}" +
              $"{(t.Session is { } s ? $" on {s.DeviceName}, mixer volume {s.Volume * 100:F0}%{(s.Muted ? " (muted)" : "")}" : "")}");
        session.AudioLost += (_, j) => log.Line($"[{Stamp()}] AUDIO LOST: {j.JumpMs:F1} ms before session frame {j.SessionFrame} (stream {j.Stream}, packet {j.PacketIndex})");
        session.Warning += (_, w) =>
        {
            log.Line($"[{Stamp()}] warning: {w.Message}");
            if (w.Kind == RecorderWarningKind.SilentWhilePlaying)
            {
                silentWhilePlaying = true;
                stopNow.Set();
            }
        };

        run.SongSaved += (_, r) => log.Line($"[{Stamp()}] {ExportArgs.Describe(r)}");
        var wavWriter = a.Flag("wav") ? new SegmentWavWriter(Path.Combine(recorder.Directory, "segments")) : null;
        var songs = new List<Segment>();
        run.SongFinished += (_, s) =>
        {
            var cover = s.Track is { } track ? recorder.CoverFor(track) : null;
            songs.Add(s);
            string duration = s.DurationSeconds is { } d ? $"{d:F0} s" : "unknown length";
            string issues = s.Issues == SegmentIssues.None ? "" : $" [{s.Issues}]";
            log.Line($"[{Stamp()}] song #{s.Number}: {s.Track?.ToString() ?? "(no track)"}: {s.Status}, {s.Seconds:F1} s of {duration}{issues}" +
                     $"{(cover is null ? "" : $", cover {cover.Size}")}");
            // The run queues the song for writing as an MP3 after this handler.
            wavWriter?.Write(s, recorder.Audio, cover?.Bytes, cover?.Size);
        };
        recorder.Note += (_, note) => log.Line($"[{Stamp()}] note: {note}");
        if (verbose) recorder.Observed += (_, e) => log.Line($"[{Stamp()}] {e.ToJson()}");

        run.Start();
        log.Line($"Recording {process} into {recorder.Directory}{(seconds > 0 ? $" for {Format.Duration(seconds)}" : "")}. Ctrl+C stops.");
        log.Line($"Songs: {export.Description}.");
        log.Line($"Track names: {(trackNames.Equals(MediaSessionMatcher.None, StringComparison.OrdinalIgnoreCase) ? "off" : trackNames.Equals(MediaSessionMatcher.Auto, StringComparison.OrdinalIgnoreCase) ? $"from {name}'s own media session, if it has one" : $"from the media session {trackNames}")}.");

        TrackInfo? shown = null;
        string? shownSource = null;
        double nextStatus = statusSeconds;
        double end = seconds > 0 ? seconds : double.MaxValue;
        while (true)
        {
            double now = clock.Elapsed.TotalSeconds;
            if (now >= end) break;
            int waitMs = (int)Math.Ceiling(Math.Max(1, (Math.Min(nextStatus, end) - now) * 1000));
            if (WaitHandle.WaitAny([stopNow.WaitHandle, Program.Cancel.Token.WaitHandle], Math.Min(waitMs, 500)) != WaitHandle.WaitTimeout) break;
            if (stopFile is not null && File.Exists(stopFile))
            {
                log.Line($"[{Stamp()}] stop file found; stopping");
                break;
            }
            string? source = recorder.TrackNamesAppId;
            if (source != shownSource)
            {
                shownSource = source;
                log.Line($"[{Stamp()}] track names: {(source is null ? "no media session" : $"media session {source}")}");
            }
            var playing = recorder.NowPlaying;
            if (playing?.Key != shown?.Key)
            {
                shown = playing;
                log.Line($"[{Stamp()}] now playing: {playing?.ToString() ?? "nothing"}");
            }
            if (clock.Elapsed.TotalSeconds >= nextStatus)
            {
                PrintStatus(session, log, Stamp());
                nextStatus += statusSeconds;
            }
        }

        if (silentWhilePlaying)
            log.Line($"Stopping: the capture is silent while {name} plays. Per the ground rules, this is not worked around.");
        string gc = Format.GcLine();
        log.Line($"[{Stamp()}] stopping{(run.Exporter.Pending > 0 ? $"; {run.Exporter.Pending} song(s) still being written" : "")}");
        var summary = run.Stop();
        var manifest = summary.Manifest;
        var exported = summary.Songs;
        log.Line();
        Format.Summary(manifest, log);
        log.Line($"  garbage collections    {gc}");
        log.Line($"  songs                  {songs.Count}: {songs.Count(s => s.Status == SegmentStatus.Complete)} complete, " +
                 $"{songs.Count(s => s.Status == SegmentStatus.Altered)} altered, {songs.Count(s => s.Status == SegmentStatus.Incomplete)} incomplete, " +
                 $"{songs.Count(s => s.Status == SegmentStatus.Untitled)} without a track");
        ExportArgs.Summarize(exported, log);
        log.Line($"  library                {Path.GetFullPath(export.Options.LibraryDirectory)}");
        log.Line($"  folder                 {recorder.Directory}{(summary.RawAudioDeleted ? $" (its {summary.RawAudioBytes / 1e6:F1} MB of raw audio deleted)" : "")}");
        if (silentWhilePlaying) return 3;
        return manifest.Totals.AudibleLosses > 0 || !manifest.Complete ? 1 : 0;
    }

    private static void PrintStatus(RecordingSession session, Tee log, string stamp)
    {
        var s = session.Stats;
        var level = session.LastLevel;
        var target = session.Target;
        string meter = target?.Session is { } ts ? $"session meter {Format.Db(ts.MeterPeak)} dBFS" : "no session";
        log.Line($"[{stamp}] {session.State}: {Format.Duration(s.Seconds)} of audio, {s.Packets} packets, " +
                 $"level {Format.Db(Math.Max(level.PeakLeft, level.PeakRight))} dBFS peak, {meter}; " +
                 $"lost {s.AudibleLosses} ({s.AudibleLossMs:F1} ms), benign jumps {s.BenignJumps}, " +
                 $"max delay {s.MaxDeliveryDelayMs:F1} ms, late {s.LatePackets}");
    }
}
