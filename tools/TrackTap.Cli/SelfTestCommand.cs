using System.Collections.Concurrent;
using System.Diagnostics;
using TrackTap.Core.Capture;
using TrackTap.Core.Recording;
using TrackTap.Core.Storage;
using TrackTap.TestAlbum;

namespace TrackTap.Cli;

/// <summary>
/// Tests the engine end to end without a player: a child process plays test-album tracks into an output device (a
/// virtual cable, so nothing is audible), the engine finds it by process name the way it finds any app, records it,
/// and the recording is compared with the source WAVs sample by sample.
/// </summary>
public static class SelfTestCommand
{
    public static int Run(Args a)
    {
        string device = a.Require("device");
        string manifestPath = Path.GetFullPath(a.Require("manifest"));
        string tracks = a.Get("tracks") ?? "1-4";
        int repeat = Math.Max(1, a.GetInt("repeat", 1));
        bool restart = a.Flag("restart");
        double chunkMinutes = a.GetDouble("chunk-minutes", 10);
        string outDir = a.Get("out-dir") ?? Path.Combine("artifacts", "selftest", $"selftest-{DateTime.Now:yyyyMMdd-HHmmss}");

        var album = AlbumManifest.Load(manifestPath);
        var ids = Args.ParseIdList(tracks, album.Tracks.Select(t => t.Id).ToList());
        if (restart && ids.Count < 2) throw new ArgException("--restart needs at least two tracks, to split between two players");
        var runs = restart ? new List<IReadOnlyList<int>> { ids.Take(ids.Count / 2).ToList(), ids.Skip(ids.Count / 2).ToList() }
                           : [ids];

        Directory.CreateDirectory(outDir);
        using var log = new Tee(Path.Combine(outDir, "selftest.log.txt"));
        string exe = Environment.ProcessPath ?? throw new InvalidOperationException("can't find this program's path");
        string targetName = Path.GetFileNameWithoutExtension(exe);
        string sessionDir = Path.Combine(outDir, "session");

        var clock = Stopwatch.StartNew();
        string Stamp() => $"{clock.Elapsed.TotalSeconds,7:F2}s";
        // Only this test's own players may become the target, not other copies of this program.
        var ourPlayers = new ConcurrentDictionary<int, bool>();
        using var session = new RecordingSession(new RecordingOptions
        {
            Directory = sessionDir,
            TargetProcessName = targetName,
            CandidateFilter = ourPlayers.ContainsKey,
            ChunkLength = TimeSpan.FromMinutes(chunkMinutes),
        });
        session.StateChanged += (_, s) => log.Line($"[{Stamp()}] {s.State}{(s.Detail is null ? "" : $": {s.Detail}")}");
        session.TargetChanged += (_, t) => log.Line($"[{Stamp()}] target: {(t is null ? "none" : $"{t.ProcessName} PID {t.ProcessId}")}");
        session.AudioLost += (_, j) => log.Line($"[{Stamp()}] AUDIO LOST: {j.JumpMs:F1} ms at session frame {j.SessionFrame}");
        session.Warning += (_, w) => log.Line($"[{Stamp()}] warning: {w.Message}");

        log.Line($"Self-test: {runs.Count} player run(s) of tracks {string.Join(" | ", runs.Select(r => string.Join(",", r)))}" +
                 $"{(repeat > 1 ? $", each played {repeat} times" : "")}, on '{device}'. The engine looks for '{targetName}'.");
        session.Start();

        var players = new List<(int Pid, List<string> Files)>();
        foreach (var run in runs)
        {
            var files = Enumerable.Repeat(run, repeat).SelectMany(r => r)
                .Select(id => Path.Combine(Path.GetDirectoryName(manifestPath)!, album.Tracks.First(t => t.Id == id).WavFile))
                .ToList();
            double seconds = repeat * run.Sum(id => album.Tracks.First(t => t.Id == id).Frames) / (double)CaptureFormat.SampleRate;
            var psi = new ProcessStartInfo(exe) { UseShellExecute = false };
            foreach (string arg in new[] { "play", "--device", device, "--manifest", manifestPath, "--tracks", string.Join(",", run),
                                           "--repeat", repeat.ToString(), "--delay-ms", "2500" })
                psi.ArgumentList.Add(arg);
            using var player = Process.Start(psi) ?? throw new InvalidOperationException("could not start the player");
            ourPlayers[player.Id] = true;
            log.Line($"[{Stamp()}] player PID {player.Id}: tracks {string.Join(",", run)}, {Format.Duration(seconds)}");
            players.Add((player.Id, files));
            bool exited = WaitForExit(player, TimeSpan.FromSeconds(seconds + 60));
            if (!exited)
            {
                log.Line($"[{Stamp()}] the player didn't finish in time; stopping it");
                player.Kill();
            }
            log.Line($"[{Stamp()}] player PID {player.Id} exited");
            // Give the engine a tick or two to see the player go and stop that stream.
            Thread.Sleep(2500);
            if (Program.Cancel.IsCancellationRequested) break;
        }

        string gc = Format.GcLine();
        var manifest = session.Stop();
        log.Line();
        Format.Summary(manifest, log);
        log.Line($"  garbage collections    {gc}");

        log.Line();
        log.Line("Sample-by-sample comparison");
        bool samplesOk = true, streamsOk = true;
        using (var reader = RecordingReader.Open(sessionDir))
        {
            foreach (var (pid, files) in players)
            {
                var streams = manifest.Streams.Where(s => s.ProcessId == pid).ToList();
                if (streams.Count != 1)
                {
                    log.Line($"  player PID {pid}: expected one stream, found {streams.Count}");
                    streamsOk = false;
                    samplesOk = false;
                    continue;
                }
                var stream = streams[0];
                log.Line($"  player PID {pid}, stream #{stream.Stream} (frames {stream.FirstFrame}..{stream.FirstFrame + stream.Frames}):");
                using var source = new SourceSequence(files);
                var result = SampleVerifier.Verify(reader, stream.FirstFrame, stream.FirstFrame + stream.Frames, source);
                result.Print(log, "    ");
                samplesOk &= result.Pass;
            }
        }

        var t = manifest.Totals;
        bool lossOk = t.AudibleLosses == 0 && t.DiscontinuityFlags == 0 && t.BackwardJumps == 0;
        bool sessionOk = manifest.Complete && manifest.Errors.Count == 0;
        bool chunksOk = manifest.Chunks.Sum(c => c.Frames) == manifest.Frames;
        log.Line();
        log.Line("Self-test verdict");
        log.Line($"  one stream per player, on its PID         {(streamsOk ? "yes" : "NO")} ({manifest.Streams.Count} stream(s) for {players.Count} player(s))");
        log.Line($"  audio matches the source sample by sample  {(samplesOk ? "yes" : "NO")}");
        log.Line($"  no lost audio or discontinuities           {(lossOk ? "yes" : "NO")}");
        log.Line($"  chunks add up to the session               {(chunksOk ? "yes" : "NO")} ({manifest.Chunks.Count} chunk(s))");
        log.Line($"  session stopped cleanly, no errors         {(sessionOk ? "yes" : "NO")}");
        bool pass = streamsOk && samplesOk && lossOk && chunksOk && sessionOk;
        log.Line(pass ? "  PASS" : "  FAIL");
        log.Line($"  log: {Path.GetFullPath(Path.Combine(outDir, "selftest.log.txt"))}");
        return pass ? 0 : 1;
    }

    private static bool WaitForExit(Process process, TimeSpan timeout)
    {
        var deadline = DateTime.UtcNow + timeout;
        while (DateTime.UtcNow < deadline)
        {
            if (process.WaitForExit(500)) return true;
            if (Program.Cancel.IsCancellationRequested)
            {
                process.Kill();
                return true;
            }
        }
        return false;
    }
}
