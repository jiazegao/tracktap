using TrackTap.Core.Storage;

namespace TrackTap.Cli;

/// <summary>The self-test's sample-by-sample comparison, run on an existing session.</summary>
public static class VerifyCommand
{
    public static int Run(Args a)
    {
        string dir = a.Require("session");
        if (File.Exists(Path.Combine(dir, "session", SessionManifest.FileName))) dir = Path.Combine(dir, "session");
        string manifestPath = a.Require("manifest");
        string tracks = a.Require("tracks");
        int repeat = Math.Max(1, a.GetInt("repeat", 1));
        var log = new Tee(null);

        using var reader = RecordingReader.Open(dir);
        long from = reader.FirstFrame, to = reader.EndFrame;
        if (a.Get("stream") is not null)
        {
            int number = a.GetInt("stream", 0);
            var session = SessionManifest.Load(Path.Combine(dir, SessionManifest.FileName));
            var stream = session.Streams.FirstOrDefault(s => s.Stream == number) ?? throw new ArgException($"the session has no stream {number}");
            from = stream.FirstFrame;
            to = stream.FirstFrame + stream.Frames;
        }

        var files = Enumerable.Repeat(PlayCommand.ManifestFiles(manifestPath, tracks), repeat).SelectMany(f => f).ToList();
        using var source = new SourceSequence(files);
        log.Line($"Comparing frames {from}..{to} with {files.Count} source file(s), {source.Frames} frames");
        var result = SampleVerifier.Verify(reader, from, to, source);
        result.Print(log);
        return result.Pass ? 0 : 1;
    }
}
