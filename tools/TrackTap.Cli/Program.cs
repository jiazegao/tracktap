using System.Globalization;
using System.Text;

namespace TrackTap.Cli;

public static class Program
{
    /// <summary>Cancelled by Ctrl+C, so long-running commands can stop cleanly and finish their files.</summary>
    public static readonly CancellationTokenSource Cancel = new();

    public static int Main(string[] args)
    {
        Console.OutputEncoding = Encoding.UTF8;
        CultureInfo.DefaultThreadCurrentCulture = CultureInfo.InvariantCulture;
        CultureInfo.DefaultThreadCurrentUICulture = CultureInfo.InvariantCulture;
        CultureInfo.CurrentCulture = CultureInfo.InvariantCulture;
        Console.CancelKeyPress += (_, e) =>
        {
            e.Cancel = true;
            if (!Cancel.IsCancellationRequested) Console.Error.WriteLine("Stopping...");
            Cancel.Cancel();
        };

        if (args.Length == 0 || args[0] is "-h" or "--help" or "help")
        {
            PrintHelp();
            return 0;
        }

        try
        {
            var a = new Args(args.Skip(1));
            return args[0] switch
            {
                "record" => RecordCommand.Run(a),
                "play" => PlayCommand.Run(a),
                "selftest" => SelfTestCommand.Run(a),
                "verify" => VerifyCommand.Run(a),
                "inspect" => InspectCommand.Run(a),
                "locate" => LocateCommand.Run(a),
                "apps" => AppsCommand.Run(a),
                "split" => SplitCommand.Run(a),
                "lookup" => LookupCommand.Run(a),
                "mp3check" => Mp3CheckCommand.Run(a),
                "encode" => EncodeCommand.Run(a),
                "presets" => ListPresets(),
                "check" => CheckCommand(a),
                _ => Unknown(args[0]),
            };
        }
        catch (ArgException ex)
        {
            Console.Error.WriteLine($"error: {ex.Message}");
            return 2;
        }
    }

    private static int ListPresets()
    {
        Console.WriteLine("Audio quality presets (--preset), smallest first; the app's settings offer the same:");
        foreach (var p in TrackTap.Core.Mp3.Mp3Presets.All)
            Console.WriteLine($"  {p.Id,-14} {p.Settings.Describe(),-26} {p.Settings.MegabytesPerMinute,5:0.00} MB/min   {p.Description}");
        Console.WriteLine("Any other constant bitrate (--bitrate 32 to 320) or VBR level (--vbr 0 to 9) works too.");
        return 0;
    }

    /// <summary>The app's self-check (docs/architecture.md, "Self-check"), with the app's folders or those under --data-dir.</summary>
    private static int CheckCommand(Args a)
    {
        var paths = a.Get("data-dir") is { } data ? TrackTap.Core.Hosting.AppPaths.Under(data) : TrackTap.Core.Hosting.AppPaths.Default;
        var (settings, problem) = TrackTap.Core.Hosting.RecorderSettings.Load(paths);
        if (problem is not null) Console.WriteLine(problem);
        var results = TrackTap.Core.Hosting.SelfCheck.Run(paths, settings);
        Console.Write(TrackTap.Core.Hosting.SelfCheck.Report(results, $"TrackTap self-check, {DateTime.Now:yyyy-MM-dd HH:mm:ss}"));
        return results.All(r => r.Passed) ? 0 : 1;
    }

    private static int Unknown(string command)
    {
        Console.Error.WriteLine($"Unknown command '{command}'.");
        PrintHelp();
        return 2;
    }

    private static void PrintHelp()
    {
        string help = """
            TrackTap console host for the engine (docs/architecture.md)

            Usage: dotnet run --project tools/TrackTap.Cli -- <command> [options]

              apps      [--verbose]
                        Lists the apps that have audio sessions and the sessions in Windows' media controls, with
                        the media session that would name each app's tracks. Read-only.
              record    --process <file name> [--name "App name"] [--track-names auto|none|<media session ID>]
                        [--seconds 0] [--out-dir dir] [--chunk-minutes 10] [--status-seconds 10]
                        [--verbose] [--stop-file path] [--wav] [--delete-audio]
                        {EXPORT}
                        Records one app (the executable that owns its audio session; see apps) and cuts its sound
                        into songs, each written as a tagged MP3 to the library (default <out-dir>\library) and
                        listed in the session's songs.jsonl, until Ctrl+C, --seconds, or the stop file appears.
                        Sound the app names no track for becomes dated recordings. --wav also writes segment
                        WAVs. Stops by itself if capture stays silent while the app plays, if the capture
                        faults, or when the disk is nearly full; won't start with too little space.
              split     --session <dir> [--out-dir dir] [--wav] [--manifest m.json] [--no-track-names] [--library dir ...]
                        Cuts a recorded session into songs offline, as the recorder does live; with --manifest,
                        checks the cuts against the test album's real boundaries. --no-track-names ignores the
                        track events, so the sound is cut at silences. --library (with the record options above)
                        makes the MP3s too, with the covers kept in the session.
              lookup    --title <t> --artist-line "Artist — Album" [--seconds N] [--country us,cn] [--lookup-cache dir | --no-cache]
                        Tries the metadata lookup (Apple's iTunes Search API) on one track.
              presets   Lists the audio quality presets for --preset.
              encode    --wav file.wav [--out file.mp3] [--preset name | --bitrate 128 | --vbr [5]] [--quieter 0]
                        Encodes a WAV with the engine's encoder, for comparing with other encoders. --quieter
                        lowers the volume by that many dB, 0 to 12.
              mp3check  (--songs songs.jsonl | --session dir) [--session dir]
                        Checks written MP3s: structure, LAME tag and exact length, tags read back, and (with FFmpeg
                        on PATH) the decoded audio against the session's: length, offset and level.
              play      --device <name> (--file f.wav ... | --manifest m.json [--tracks 1-4]) [--repeat 1]
                        [--delay-ms 0] [--lead-ms 500] [--tail-ms 1000]
                        Plays WAV files back to back on one output device (used by selftest).
              selftest  --device <name> --manifest <file> [--tracks 1-4] [--repeat 1] [--restart] [--chunk-minutes 10]
                        Plays test-album tracks from a child process, records it with the engine (found by name, like
                        any app) and compares the recording with the source sample by sample. --restart
                        splits the tracks between two player processes, so the engine must follow a new PID.
              verify    --session <dir> --manifest <file> --tracks <list> [--repeat 1] [--stream <n>]
                        The sample-by-sample comparison on its own.
              inspect   --session <dir> [--csv packets.csv]
                        A session's streams, chunks and totals; re-checks the packet stamps for lost audio.
              check     [--data-dir dir]
                        The app's self-check: LAME, tags, covers, Windows' media controls, the audio-session scan
                        and the app's folders (or those under --data-dir), without recording.
              locate    --process <file name> [--repeat 1]
                        What the locator sees: candidate processes, their audio sessions and the chosen target.
                        --repeat N scans N times and reports the time per scan and any handle growth.
            """;
        Console.WriteLine(help.Replace("{EXPORT}", ExportArgs.Usage, StringComparison.Ordinal));
    }
}
