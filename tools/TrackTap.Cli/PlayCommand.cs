using TrackTap.TestAlbum;
using NAudio.CoreAudioApi;
using NAudio.Wave;
using NAudio.Wave.SampleProviders;

namespace TrackTap.Cli;

/// <summary>Plays WAV files back to back on one output device. The self-test uses it to make a known signal.</summary>
public static class PlayCommand
{
    public static int Run(Args a)
    {
        string deviceName = a.Require("device");
        var files = ResolveFiles(a);
        int repeat = Math.Max(1, a.GetInt("repeat", 1));
        int delayMs = a.GetInt("delay-ms", 0);
        // Windows fades a new stream in over about 10 ms and cuts the end off when it stops, so pad both ends with
        // silence: otherwise the first and last samples of the test album are lost.
        int leadMs = a.GetInt("lead-ms", 500);
        int tailMs = a.GetInt("tail-ms", 1000);

        using var enumerator = new MMDeviceEnumerator();
        var device = Devices.FindRender(enumerator, deviceName);
        var readers = new List<WaveFileReader>();
        try
        {
            var parts = new List<ISampleProvider>();
            for (int r = 0; r < repeat; r++)
            {
                foreach (string file in files)
                {
                    var reader = new WaveFileReader(file);
                    readers.Add(reader);
                    parts.Add(reader.ToSampleProvider());
                }
            }
            var format = parts[0].WaveFormat;
            parts.Insert(0, new SilenceSamples(format, leadMs));
            parts.Add(new SilenceSamples(format, tailMs));
            var source = new ConcatenatingSampleProvider(parts);
#pragma warning disable CS0618 // NAudio 3 prefers WasapiPlayerBuilder; the classic shared-mode player is enough for a test signal.
            using var output = new WasapiOut(device, AudioClientShareMode.Shared, true, 100);
#pragma warning restore CS0618
            output.Init(source);
            Console.WriteLine($"play: PID {Environment.ProcessId}, {files.Count} file(s) x{repeat}, " +
                              $"{readers.Sum(r => r.TotalTime.TotalSeconds):F1} s on {device.FriendlyName}");
            if (delayMs > 0) Thread.Sleep(delayMs);

            using var done = new ManualResetEventSlim();
            output.PlaybackStopped += (_, e) =>
            {
                if (e.Exception is not null) Console.Error.WriteLine($"play: {e.Exception.Message}");
                done.Set();
            };
            output.Play();
            WaitHandle.WaitAny([done.WaitHandle, Program.Cancel.Token.WaitHandle]);
            output.Stop();
        }
        finally
        {
            foreach (var reader in readers) reader.Dispose();
        }
        return 0;
    }

    /// <summary>The WAV files to play, from --manifest and --tracks or from --file.</summary>
    public static List<string> ResolveFiles(Args a)
    {
        if (a.Get("manifest") is { } manifestPath)
            return ManifestFiles(manifestPath, a.Get("tracks") ?? "all");
        var files = a.GetAll("file").ToList();
        if (files.Count == 0) throw new ArgException("give --file <wav> (repeatable) or --manifest <file>");
        return files;
    }

    public static List<string> ManifestFiles(string manifestPath, string tracks)
    {
        var manifest = AlbumManifest.Load(manifestPath);
        string dir = Path.GetDirectoryName(Path.GetFullPath(manifestPath))!;
        var ids = Args.ParseIdList(tracks, manifest.Tracks.Select(t => t.Id).ToList());
        return ids.Select(id => manifest.Tracks.FirstOrDefault(t => t.Id == id) ?? throw new ArgException($"track {id} is not in the manifest"))
                  .Select(t => Path.Combine(dir, t.WavFile))
                  .ToList();
    }
}

/// <summary>A fixed length of digital silence.</summary>
internal sealed class SilenceSamples(WaveFormat format, int milliseconds) : ISampleProvider
{
    private long _remaining = (long)format.SampleRate * format.Channels * milliseconds / 1000;

    public WaveFormat WaveFormat { get; } = format;

    public int Read(Span<float> buffer)
    {
        int n = (int)Math.Min(buffer.Length, _remaining);
        buffer[..n].Clear();
        _remaining -= n;
        return n;
    }
}

public static class Devices
{
    public static MMDevice FindRender(MMDeviceEnumerator enumerator, string nameFragment)
    {
        var all = enumerator.EnumerateAudioEndPoints(DataFlow.Render, DeviceState.Active).ToList();
        var matches = all.Where(d => d.FriendlyName.Contains(nameFragment, StringComparison.OrdinalIgnoreCase)).ToList();
        if (matches.Count == 1) return matches[0];
        string list = string.Join(", ", all.Select(d => $"'{d.FriendlyName}'"));
        throw new ArgException(matches.Count == 0
            ? $"no active output device matches '{nameFragment}'. Devices: {list}"
            : $"'{nameFragment}' matches several devices: {string.Join(", ", matches.Select(d => $"'{d.FriendlyName}'"))}");
    }
}
