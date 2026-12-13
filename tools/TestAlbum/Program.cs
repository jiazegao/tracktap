using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using TrackTap.TestAlbum;

// Synthetic test album for the recorder (docs/architecture.md, "The test album"): exact-length tracks with one-sample clicks
// at the start and end of each, written as 16-bit WAV masters and encoded to tagged ALAC .m4a.

CultureInfo.CurrentCulture = CultureInfo.InvariantCulture;
return Generator.Run(args);

internal sealed record TrackSpec(
    int Id, string Title, string Album, int TrackNumber, int TrackCount, string Signature,
    double? ToneHz, double LevelDbfs, double ToneSeconds, double SilenceSeconds, string Content)
{
    public double QuietFrom { get; init; }
    public double QuietTo { get; init; }
    public double QuietDbfs { get; init; }
    public bool HasQuiet => QuietTo > QuietFrom;
}

internal static class Generator
{
    private const int SampleRate = 44100;
    // Start clicks are positive and end clicks negative, so the end click of one track and the start click of
    // the next (adjacent samples at a gapless boundary) form a sharp -/+ doublet instead of a wide pulse.
    private const double ClickAmplitude = 0.9;
    private const double EndClickAmplitude = -0.9;
    private const double SweepFadeOutSeconds = 0.1;
    private const string Artist = "TrackTap Test Signals";
    private const string AlbumA = "TrackTap Test Album";
    private const string AlbumB = "TrackTap Test Album B";
    private const int Year = 2026;

    private static readonly TrackSpec[] Specs =
    [
        new(1, "Tone A", AlbumA, 1, 7, "tone", 440, -12, 30, 2, "440 Hz sine at -12 dBFS for 30 s, then 2 s of digital silence (basic cut, level)"),
        new(2, "Tone B", AlbumA, 2, 7, "tone", 660, -12, 30, 0, "660 Hz sine at -12 dBFS for 30 s, no trailing silence (gapless cut into track 3)"),
        new(3, "Tone C", AlbumA, 3, 7, "tone", 880, -12, 30, 0, "880 Hz sine at -12 dBFS for 30 s, starts immediately (gapless cut)"),
        new(4, "Short", AlbumA, 4, 7, "tone", 1000, -12, 5, 0, "1 kHz sine at -12 dBFS for 5 s (very short songs)"),
        new(5, "Quiet Middle", AlbumA, 5, 7, "tone", 550, -12, 30, 0, "550 Hz sine at -12 dBFS for 30 s, 13.5-16.5 s at -70 dBFS with 10 ms ramps (no false cut on quiet passages)")
            { QuietFrom = 13.5, QuietTo = 16.5, QuietDbfs = -70 },
        new(6, "Sweep", AlbumA, 6, 7, "sweep", null, -18, 60, 0, "Logarithmic sweep 20 Hz to 20 kHz at -18 dBFS for 60 s, faded out over the last 100 ms (resampling and filtering)"),
        new(7, "Tone A", AlbumB, 1, 1, "tone", 330, -12, 20, 2, "330 Hz sine at -12 dBFS for 20 s, then 2 s of silence; same title as track 1, other album (duplicate titles)"),
        new(8, "Long", AlbumA, 7, 7, "noise", null, -20, 1200, 0, "Pink noise at -20 dBFS RMS for 20 minutes (drift and dropouts)"),
    ];

    public static int Run(string[] args)
    {
        string outDir = Path.Combine("artifacts", "test-album");
        string trackList = "1-7";
        string format = "alac";
        string ffmpeg = "ffmpeg";
        bool encode = true;
        for (int i = 0; i < args.Length; i++)
        {
            string next() => i + 1 < args.Length ? args[++i] : throw new ArgumentException($"{args[i]} needs a value");
            switch (args[i])
            {
                case "--out": outDir = next(); break;
                case "--tracks": trackList = next(); break;
                case "--format": format = next().ToLowerInvariant(); break;
                case "--ffmpeg": ffmpeg = next(); break;
                case "--no-encode": encode = false; break;
                case "-h" or "--help":
                    Console.WriteLine("""
                        Usage: dotnet run --project tools/TestAlbum -- [--out artifacts/test-album] [--tracks 1-7|all|1,3,5]
                                                                       [--format alac|aac] [--ffmpeg path] [--no-encode]
                        Tracks 1-7 take about 4 minutes to play; "all" adds track 8, 20 minutes of pink noise.
                        """);
                    return 0;
                default:
                    Console.Error.WriteLine($"Unknown option {args[i]}; see --help.");
                    return 2;
            }
        }
        if (format is not ("alac" or "aac"))
        {
            Console.Error.WriteLine("--format must be alac or aac");
            return 2;
        }

        var ids = ParseIds(trackList);
        var specs = Specs.Where(s => ids.Contains(s.Id)).ToList();
        Directory.CreateDirectory(outDir);
        if (encode && !FfmpegWorks(ffmpeg))
        {
            Console.Error.WriteLine($"FFmpeg not found ('{ffmpeg}'). Install it (winget install Gyan.FFmpeg, then open a new terminal), pass --ffmpeg <path>, or use --no-encode.");
            return 1;
        }

        var manifest = new AlbumManifest
        {
            CreatedUtc = DateTimeOffset.UtcNow,
            ClickAmplitude = ClickAmplitude,
            EndClickAmplitude = EndClickAmplitude,
            Format = encode ? format : "wav",
        };
        foreach (var spec in specs)
        {
            string stem = $"{spec.Id:00} {spec.Title}";
            string wavName = stem + ".wav";
            string encodedName = stem + ".m4a";
            var sw = Stopwatch.StartNew();
            var (frames, clicks, sha) = WriteTrack(spec, Path.Combine(outDir, wavName));
            string status = "";
            if (encode)
            {
                Encode(ffmpeg, Path.Combine(outDir, wavName), Path.Combine(outDir, encodedName), spec, format);
                if (format == "alac")
                {
                    string decoded = DecodedSha256(ffmpeg, Path.Combine(outDir, encodedName));
                    status = decoded == sha ? "ALAC round trip identical" : "ALAC ROUND TRIP DIFFERS";
                }
            }
            manifest.Tracks.Add(new ManifestTrack
            {
                Id = spec.Id, Title = spec.Title, Artist = Artist, Album = spec.Album, AlbumArtist = Artist,
                TrackNumber = spec.TrackNumber, TrackCount = spec.TrackCount, Year = Year, Content = spec.Content,
                Signature = spec.Signature, ToneHz = spec.ToneHz, LevelDbfs = spec.LevelDbfs,
                Frames = frames, Clicks = clicks, SilenceFrames = (long)Math.Round(spec.SilenceSeconds * SampleRate),
                WavFile = wavName, EncodedFile = encode ? encodedName : "", PcmSha256 = sha,
            });
            Console.WriteLine($"  {stem,-18} {frames,9} frames ({frames / (double)SampleRate,7:F2} s)  {sw.Elapsed.TotalSeconds,5:F1} s  {status}");
        }

        string manifestPath = Path.Combine(outDir, "manifest.json");
        manifest.Save(manifestPath);
        Console.WriteLine($"Manifest: {Path.GetFullPath(manifestPath)}");
        if (encode)
        {
            Console.WriteLine($"Import the .m4a files in {Path.GetFullPath(outDir)} into the player you want to test, as local files.");
            Console.WriteLine($"Album \"{AlbumA}\" plays tracks in order 1-6 (five track changes); track 7 is on \"{AlbumB}\".");
        }
        return 0;
    }

    private static HashSet<int> ParseIds(string text)
    {
        if (text.Equals("all", StringComparison.OrdinalIgnoreCase)) return Specs.Select(s => s.Id).ToHashSet();
        var ids = new HashSet<int>();
        foreach (string part in text.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            string[] range = part.Split('-', 2);
            int from = int.Parse(range[0], CultureInfo.InvariantCulture);
            int to = range.Length == 2 ? int.Parse(range[1], CultureInfo.InvariantCulture) : from;
            for (int id = from; id <= to; id++) ids.Add(id);
        }
        return ids;
    }

    /// <summary>Writes one track as 16-bit stereo WAV (identical channels) and returns frames, clicks and PCM SHA-256.</summary>
    private static (long Frames, long[] Clicks, string Sha256) WriteTrack(TrackSpec spec, string path)
    {
        long toneFrames = (long)Math.Round(spec.ToneSeconds * SampleRate);
        long silenceFrames = (long)Math.Round(spec.SilenceSeconds * SampleRate);
        long frames = toneFrames + silenceFrames;
        long[] clicks = [0, toneFrames - 1];
        Func<long, double> signal = CreateSignal(spec, toneFrames);

        using var wav = new WavWriter(path, SampleRate, 2);
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var block = new short[8192 * 2];
        long frame = 0;
        while (frame < frames)
        {
            int n = (int)Math.Min(8192, frames - frame);
            for (int i = 0; i < n; i++, frame++)
            {
                double value = frame < toneFrames ? signal(frame) : 0.0;
                if (frame == clicks[0]) value = ClickAmplitude;
                else if (frame == clicks[1]) value = EndClickAmplitude;
                short s = (short)Math.Clamp(Math.Round(value * 32767.0), short.MinValue, short.MaxValue);
                block[2 * i] = s;
                block[2 * i + 1] = s;
            }
            var bytes = MemoryMarshal.AsBytes(block.AsSpan(0, n * 2));
            wav.Write(bytes);
            hash.AppendData(bytes);
        }
        return (frames, clicks, Convert.ToHexStringLower(hash.GetHashAndReset()));
    }

    /// <summary>The signal for frame n of the tone part. Called in frame order (the noise generator keeps state).</summary>
    private static Func<long, double> CreateSignal(TrackSpec spec, long toneFrames)
    {
        double amp = DbToAmplitude(spec.LevelDbfs);
        switch (spec.Signature)
        {
            case "tone":
            {
                double w = 2 * Math.PI * spec.ToneHz!.Value / SampleRate;
                if (!spec.HasQuiet) return n => amp * Math.Sin(w * n);
                double quiet = DbToAmplitude(spec.QuietDbfs);
                long from = (long)(spec.QuietFrom * SampleRate), to = (long)(spec.QuietTo * SampleRate), ramp = SampleRate / 100;
                return n =>
                {
                    double gain;
                    if (n < from - ramp || n >= to + ramp) gain = amp;
                    else if (n >= from && n < to) gain = quiet;
                    else if (n < from) gain = amp + (quiet - amp) * (n - (from - ramp)) / (double)ramp;
                    else gain = quiet + (amp - quiet) * (n - to) / (double)ramp;
                    return gain * Math.Sin(w * n);
                };
            }
            case "sweep":
            {
                // Fading out keeps the near-20 kHz tail from masking the clicks at the next track boundary.
                double f1 = 20, f2 = 20000, seconds = toneFrames / (double)SampleRate, k = Math.Log(f2 / f1);
                long fadeFrames = (long)(SweepFadeOutSeconds * SampleRate), fadeStart = toneFrames - fadeFrames;
                return n =>
                {
                    double t = n / (double)SampleRate;
                    double gain = n < fadeStart ? amp : amp * (toneFrames - n) / (double)fadeFrames;
                    return gain * Math.Sin(2 * Math.PI * f1 * seconds / k * (Math.Exp(t * k / seconds) - 1));
                };
            }
            case "noise":
            {
                // Paul Kellet's pink filter, scaled to the target RMS using a 10 s calibration run with the same seed.
                const int seed = 20261212;
                var calibration = PinkNoise(seed);
                double sum = 0;
                int count = SampleRate * 10;
                for (int i = 0; i < count; i++) { double v = calibration(); sum += v * v; }
                double scale = amp / Math.Sqrt(sum / count);
                var pink = PinkNoise(seed);
                return _ => pink() * scale;
            }
            default:
                throw new InvalidOperationException(spec.Signature);
        }
    }

    private static Func<double> PinkNoise(int seed)
    {
        var rng = new Random(seed);
        double b0 = 0, b1 = 0, b2 = 0, b3 = 0, b4 = 0, b5 = 0, b6 = 0;
        return () =>
        {
            double white = rng.NextDouble() * 2 - 1;
            b0 = 0.99886 * b0 + white * 0.0555179;
            b1 = 0.99332 * b1 + white * 0.0750759;
            b2 = 0.96900 * b2 + white * 0.1538520;
            b3 = 0.86650 * b3 + white * 0.3104856;
            b4 = 0.55000 * b4 + white * 0.5329522;
            b5 = -0.7616 * b5 - white * 0.0168980;
            double pink = b0 + b1 + b2 + b3 + b4 + b5 + b6 + white * 0.5362;
            b6 = white * 0.115926;
            return pink;
        };
    }

    private static double DbToAmplitude(double db) => Math.Pow(10, db / 20);

    private static bool FfmpegWorks(string ffmpeg)
    {
        try
        {
            var (code, _, _) = RunProcess(ffmpeg, ["-hide_banner", "-version"]);
            return code == 0;
        }
        catch (Win32Exception)
        {
            return false;
        }
    }

    private static void Encode(string ffmpeg, string wav, string output, TrackSpec spec, string format)
    {
        var args = new List<string> { "-hide_banner", "-loglevel", "error", "-y", "-i", wav, "-map_metadata", "-1" };
        args.AddRange(format == "aac" ? ["-c:a", "aac", "-b:a", "256k"] : ["-c:a", "alac"]);
        args.AddRange([
            "-metadata", $"title={spec.Title}",
            "-metadata", $"artist={Artist}",
            "-metadata", $"album_artist={Artist}",
            "-metadata", $"album={spec.Album}",
            "-metadata", $"track={spec.TrackNumber}/{spec.TrackCount}",
            "-metadata", $"date={Year}",
            "-metadata", "genre=Test",
            output,
        ]);
        var (code, _, err) = RunProcess(ffmpeg, args);
        if (code != 0) throw new InvalidOperationException($"ffmpeg failed for {wav}: {err}");
    }

    /// <summary>Decodes the file to raw 16-bit PCM with FFmpeg and hashes it, to prove the encode is lossless.</summary>
    private static string DecodedSha256(string ffmpeg, string file)
    {
        var psi = new ProcessStartInfo(ffmpeg) { UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true };
        foreach (string arg in new[] { "-hide_banner", "-loglevel", "error", "-i", file, "-f", "s16le", "-acodec", "pcm_s16le", "-" })
            psi.ArgumentList.Add(arg);
        using var process = Process.Start(psi)!;
        var stderr = process.StandardError.ReadToEndAsync();
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var buffer = new byte[1 << 16];
        int read;
        while ((read = process.StandardOutput.BaseStream.Read(buffer)) > 0) hash.AppendData(buffer, 0, read);
        process.WaitForExit();
        if (process.ExitCode != 0) throw new InvalidOperationException($"ffmpeg could not decode {file}: {stderr.Result}");
        return Convert.ToHexStringLower(hash.GetHashAndReset());
    }

    private static (int ExitCode, string StdOut, string StdErr) RunProcess(string file, IEnumerable<string> args)
    {
        var psi = new ProcessStartInfo(file) { UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true };
        foreach (string arg in args) psi.ArgumentList.Add(arg);
        using var process = Process.Start(psi)!;
        var stdout = process.StandardOutput.ReadToEndAsync();
        var stderr = process.StandardError.ReadToEndAsync();
        process.WaitForExit();
        return (process.ExitCode, stdout.Result, stderr.Result);
    }
}

/// <summary>Minimal 16-bit PCM WAV writer; the RIFF sizes are filled in on Dispose.</summary>
internal sealed class WavWriter : IDisposable
{
    private readonly FileStream _stream;
    private readonly int _sampleRate;
    private readonly int _channels;
    private long _dataBytes;

    public WavWriter(string path, int sampleRate, int channels)
    {
        _sampleRate = sampleRate;
        _channels = channels;
        _stream = File.Create(path);
        WriteHeader();
    }

    public void Write(ReadOnlySpan<byte> data)
    {
        _stream.Write(data);
        _dataBytes += data.Length;
    }

    private void WriteHeader()
    {
        int blockAlign = _channels * 2;
        Span<byte> h = stackalloc byte[44];
        "RIFF"u8.CopyTo(h);
        BitConverter.TryWriteBytes(h[4..], (uint)(36 + _dataBytes));
        "WAVE"u8.CopyTo(h[8..]);
        "fmt "u8.CopyTo(h[12..]);
        BitConverter.TryWriteBytes(h[16..], 16u);
        BitConverter.TryWriteBytes(h[20..], (ushort)1);
        BitConverter.TryWriteBytes(h[22..], (ushort)_channels);
        BitConverter.TryWriteBytes(h[24..], (uint)_sampleRate);
        BitConverter.TryWriteBytes(h[28..], (uint)(_sampleRate * blockAlign));
        BitConverter.TryWriteBytes(h[32..], (ushort)blockAlign);
        BitConverter.TryWriteBytes(h[34..], (ushort)16);
        "data"u8.CopyTo(h[36..]);
        BitConverter.TryWriteBytes(h[40..], (uint)_dataBytes);
        _stream.Write(h);
    }

    public void Dispose()
    {
        _stream.Position = 0;
        WriteHeader();
        _stream.Dispose();
    }
}
