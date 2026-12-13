using System.Diagnostics;
using System.Text;
using TrackTap.Core.Capture;
using TrackTap.Core.Locator;
using TrackTap.Core.Mp3;
using TrackTap.Core.Segmenting;
using TrackTap.Core.Tagging;
using Windows.Media.Control;

namespace TrackTap.Core.Hosting;

/// <param name="Passed">False only when something a recording needs is broken.</param>
public sealed record CheckResult(string Name, bool Passed, string Detail);

/// <summary>
/// Checks, without recording, that everything saving a song needs works here (docs/architecture.md, "Self-check"):
/// LAME, the tagger, WIC for covers, Windows' media controls, the audio-session scan and the folders. It is meant
/// for a published build, where a missing native library would otherwise show only when the first song is saved.
/// </summary>
/// <remarks>Run it on an MTA thread (not a UI thread): it creates Core Audio objects for the scan.</remarks>
public static class SelfCheck
{
    public static List<CheckResult> Run(AppPaths paths, RecorderSettings settings)
    {
        var results = new List<CheckResult>();
        byte[]? mp3 = null;
        Check(results, "LAME", () =>
        {
            var parts = new[] { new FrameRange(0, CaptureFormat.SampleRate) };
            var details = new List<string>();
            foreach (var encoding in new[] { Mp3Settings.Cbr(128), Mp3Settings.Vbr(2) })
            {
                using var output = new MemoryStream();
                var result = Mp3Encoder.Encode(Tone(), parts, output, encoding);
                var info = Mp3Info.Read(output.ToArray());
                if (info.Samples != CaptureFormat.SampleRate)
                    throw new InvalidDataException($"{encoding.Describe()} decodes to {info.Samples} samples, not {CaptureFormat.SampleRate}");
                details.Add($"{encoding.Describe()} ({result.Bytes:N0} bytes)");
                mp3 ??= output.ToArray();
            }
            return $"{Mp3Info.Read(mp3!).Encoder}; one second of tone at {string.Join(" and ", details)}, exact length";
        });

        CoverImage? cover = null;
        Check(results, "Covers", () =>
        {
            cover = CoverArt.Prepare(TestBitmap(800, 800)) ?? throw new InvalidDataException("WIC couldn't read a generated bitmap");
            return $"an 800 px bitmap became a {cover.Width} px JPEG of {cover.Bytes.Length:N0} bytes";
        });

        Check(results, "Tags", () =>
        {
            if (mp3 is null) throw new InvalidOperationException("there is no MP3 to tag, because LAME failed");
            string file = Path.Combine(Path.GetTempPath(), $"~ttap-check-{Guid.NewGuid():N}.mp3");
            try
            {
                File.WriteAllBytes(file, mp3);
                var tags = new SongTags { Title = "Glass Harbor", Artist = "The Paper Lanterns", Album = "Night Ferries", TrackNumber = 3, TrackCount = 11 };
                Mp3Tagger.Write(file, tags, cover);
                var (read, version, pictures, _) = Mp3Tagger.Read(file);
                if (read.Title != tags.Title || read.TrackNumber != 3) throw new InvalidDataException("the tags read back differ");
                return $"ID3v2.{version}, title and track read back, {pictures} cover";
            }
            finally
            {
                File.Delete(file);
            }
        });

        Check(results, "SMTC", () =>
        {
            var request = GlobalSystemMediaTransportControlsSessionManager.RequestAsync().AsTask();
            if (!request.Wait(TimeSpan.FromSeconds(10))) throw new TimeoutException("the media-session manager didn't answer within 10 s");
            int sessions = request.Result.GetSessions().Count;
            return $"media-session manager ready, {sessions} session{(sessions == 1 ? "" : "s")} now";
        });

        Check(results, "Audio sessions", () =>
        {
            int apps;
            using (var appScanner = new AudioAppScanner()) apps = appScanner.Scan().Count;
            string found = $"{apps} app{(apps == 1 ? " has" : "s have")} audio sessions now";
            if (!settings.HasTarget) return $"{found}; no app is chosen to record yet";
            using var scanner = new SystemTargetScanner(settings.TargetApp);
            var scan = scanner.Scan();
            if (TargetSelector.Choose(scan, null) is not { } candidate) return $"{found}; {settings.TargetName} isn't running";
            var target = TargetSelector.Describe(scan, candidate);
            return $"{found}; {target.ProcessName} PID {target.ProcessId}" +
                   (target.Session is not { } session ? ", no audio session yet" : $", {session.State} on {session.DeviceName}, mixer volume {session.Volume * 100:F0}%");
        });

        foreach (var (name, folder) in new[]
                 {
                     ("Settings folder", paths.RoamingDirectory),
                     ("Data folder", paths.LocalDirectory),
                     ("Library folder", settings.LibraryFolder),
                     ("Recordings folder", settings.RecordingsFolder),
                 })
        {
            Check(results, name, () =>
            {
                Directory.CreateDirectory(folder);
                string probe = Path.Combine(folder, $"~ttap-check-{Guid.NewGuid():N}.tmp");
                File.WriteAllText(probe, "check");
                File.Delete(probe);
                string free = DiskSpace.Free(folder) is { } f ? $", {DiskSpace.Size(f.Bytes)} free on {f.Root}" : "";
                return $"{folder} is writable{free}";
            });
        }
        return results;
    }

    /// <summary>The results as text, one line each, with a verdict at the end.</summary>
    public static string Report(IReadOnlyList<CheckResult> results, string heading)
    {
        var text = new StringBuilder(heading).AppendLine().AppendLine();
        foreach (var r in results) text.AppendLine($"{(r.Passed ? "pass" : "FAIL")}  {r.Name,-18} {r.Detail}");
        text.AppendLine().AppendLine(results.All(r => r.Passed) ? "All checks passed." : $"{results.Count(r => !r.Passed)} check(s) failed.");
        return text.ToString();
    }

    private static void Check(List<CheckResult> results, string name, Func<string> check)
    {
        var watch = Stopwatch.StartNew();
        try
        {
            string detail = check();
            results.Add(new CheckResult(name, true, $"{detail} ({watch.ElapsedMilliseconds} ms)"));
        }
        catch (Exception ex)
        {
            var inner = ex is AggregateException { InnerException: { } e } ? e : ex;
            results.Add(new CheckResult(name, false, $"{inner.GetType().Name}: {inner.Message}"));
        }
    }

    /// <summary>One second of 440 Hz at −12 dBFS.</summary>
    private static MemoryAudioSource Tone()
    {
        var samples = new short[CaptureFormat.SampleRate * CaptureFormat.Channels];
        for (int i = 0; i < CaptureFormat.SampleRate; i++)
        {
            short v = (short)Math.Round(8231 * Math.Sin(2 * Math.PI * 440 * i / CaptureFormat.SampleRate));
            samples[2 * i] = v;
            samples[2 * i + 1] = v;
        }
        return new MemoryAudioSource(samples);
    }

    /// <summary>A 24-bit BMP with a gradient, built by hand so WIC has something real to decode.</summary>
    private static byte[] TestBitmap(int width, int height)
    {
        int stride = (width * 3 + 3) & ~3;
        int size = 54 + stride * height;
        var bmp = new byte[size];
        bmp[0] = (byte)'B';
        bmp[1] = (byte)'M';
        BitConverter.TryWriteBytes(bmp.AsSpan(2), size);
        BitConverter.TryWriteBytes(bmp.AsSpan(10), 54);
        BitConverter.TryWriteBytes(bmp.AsSpan(14), 40);
        BitConverter.TryWriteBytes(bmp.AsSpan(18), width);
        BitConverter.TryWriteBytes(bmp.AsSpan(22), height);
        BitConverter.TryWriteBytes(bmp.AsSpan(26), (short)1);
        BitConverter.TryWriteBytes(bmp.AsSpan(28), (short)24);
        for (int y = 0; y < height; y++)
        {
            for (int x = 0; x < width; x++)
            {
                int i = 54 + y * stride + x * 3;
                bmp[i] = (byte)(x * 255 / width);
                bmp[i + 1] = (byte)(y * 255 / height);
                bmp[i + 2] = 128;
            }
        }
        return bmp;
    }
}
