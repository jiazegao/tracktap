using System.Diagnostics;
using System.Runtime.InteropServices;
using TrackTap.Core.Capture;
using TrackTap.Core.Library;
using TrackTap.Core.Mp3;
using TrackTap.Core.Segmenting;
using TrackTap.Core.Storage;
using TrackTap.Core.Tagging;

namespace TrackTap.Cli;

/// <summary>
/// Checks the MP3s a record or split run wrote, from its songs.jsonl (docs/architecture.md, "Tests"):
/// <list type="bullet">
/// <item>the file's structure: ID3v2.3, the Info/Xing frame and its LAME delay and padding, nothing after the audio;</item>
/// <item>its length from the LAME tag against the song's frame count (exact if the gapless data is right);</item>
/// <item>the tags read back against what songs.jsonl says was written, and the cover;</item>
/// <item>with FFmpeg on PATH, the decoded audio against the session's: the same length, no offset (cross-correlation)
/// and the same level, allowing for the volume the song was saved at.</item>
/// </list>
/// </summary>
public static class Mp3CheckCommand
{
    private const int MaxLag = 2304;
    private const double MaxLevelDb = 1.0;

    public static int Run(Args a)
    {
        string songsPath = a.Get("songs") ?? Path.Combine(a.Require("session"), SongRecord.FileName);
        if (!File.Exists(songsPath)) throw new ArgException($"{songsPath} doesn't exist");
        string? sessionDir = a.Get("session") ?? FindSession(Path.GetDirectoryName(Path.GetFullPath(songsPath))!);
        if (sessionDir is not null && File.Exists(Path.Combine(sessionDir, "session", SessionManifest.FileName))) sessionDir = Path.Combine(sessionDir, "session");
        bool ffmpeg = FfmpegAvailable();
        var records = SongRecord.ReadAll(songsPath);
        using var audio = sessionDir is null ? null : OpenAudio(sessionDir);

        Console.WriteLine($"Checking {records.Count(r => r.Outcome == "written")} MP3(s) from {songsPath}");
        Console.WriteLine($"  audio to compare: {(audio is null ? "none (no session found)" : sessionDir)}; FFmpeg: {(ffmpeg ? "yes" : "not on PATH, so no decoding")}");
        Console.WriteLine();
        bool pass = true;
        int checkedCount = 0;
        foreach (var record in records)
        {
            if (record.Outcome != "written" || record.Library is null || record.File is null)
            {
                Console.WriteLine($"  #{record.Number,-3} {record.Outcome}{(record.Detail is null ? "" : $": {record.Detail}")}");
                continue;
            }
            checkedCount++;
            var problems = new List<string>();
            string path = Path.Combine(record.Library, record.File);
            if (!File.Exists(path))
            {
                Console.WriteLine($"  #{record.Number,-3} MISSING {path}");
                pass = false;
                continue;
            }

            long expected = record.Parts.Sum(p => p[1] - p[0]);
            var info = Mp3Info.Read(path);
            if (info.Id3v2Version != 3) problems.Add($"ID3v2.{info.Id3v2Version}");
            if (info.InfoTag is null || info.Encoder is null) problems.Add("no LAME tag");
            if (info.Samples != expected) problems.Add($"LAME tag says {info.Samples} samples, the song has {expected}");
            if (info.TagFrames != info.AudioFrames) problems.Add($"tag counts {info.TagFrames} frames, the file has {info.AudioFrames}");
            if (info.HasId3v1 || info.TrailingBytes > 0) problems.Add("data after the audio");

            var (tags, version, pictures, cover) = Mp3Tagger.Read(path);
            if (version != 3) problems.Add($"TagLib reads ID3v2.{version}");
            if (tags != record.Tags) problems.Add($"tags read back differ: {tags}");
            if ((record.Cover is not null) != (pictures == 1)) problems.Add($"{pictures} picture(s); songs.jsonl says {record.Cover ?? "none"}");
            string coverText = cover is null ? "no cover" : $"cover {CoverArt.Inspect(cover).Width}x{CoverArt.Inspect(cover).Height} {cover.Length / 1024.0:F0} KB";

            string decodedText = "";
            if (ffmpeg && audio is not null)
            {
                var decoded = Decode(path);
                var source = Read(audio, record.Parts);
                long decodedFrames = decoded.Length / CaptureFormat.Channels;
                if (decodedFrames != expected) problems.Add($"FFmpeg decodes {decodedFrames} frames, the song has {expected}");
                var (lag, correlation) = BestLag(source, decoded);
                double level = LevelDb(decoded) - LevelDb(source) + (record.QuieterDb ?? 0);
                if (lag != 0) problems.Add($"decoded audio is offset by {lag} frames");
                // LAME at 128 kbps CBR comes out about 0.45 dB quieter (its quantizer rounds towards zero; FFmpeg's
                // own LAME does the same), so only a larger difference means something is wrong.
                if (Math.Abs(level) > MaxLevelDb) problems.Add($"level differs by {level:F2} dB");
                decodedText = $"decoded {decodedFrames - expected:+0;-0;0} frames, offset {lag}, correlation {correlation:F4}, level {Signed(level)} dB{(record.QuieterDb is > 0 and int quieter ? $" after the {quieter} dB it was lowered by" : "")}; ";
            }

            pass &= problems.Count == 0;
            Console.WriteLine($"  #{record.Number,-3} {(problems.Count == 0 ? "ok  " : "FAIL")} {record.File}");
            Console.WriteLine($"         {info.InfoTag} {info.Encoder}, delay {info.EncoderDelay}, padding {info.Padding}, {info.AudioFrames} frames, " +
                              $"{info.MinKbps}{(info.MaxKbps != info.MinKbps ? $"-{info.MaxKbps}" : "")} kbps, {expected / (double)CaptureFormat.SampleRate:F2} s exact; " +
                              $"{decodedText}{coverText}");
            Console.WriteLine($"         tags: {tags}");
            foreach (string problem in problems) Console.WriteLine($"         PROBLEM: {problem}");
        }
        Console.WriteLine();
        Console.WriteLine(pass ? $"PASS: {checkedCount} MP3(s) checked" : "FAIL");
        return pass ? 0 : 1;
    }

    /// <summary>The session that holds the audio: the songs.jsonl's folder or its parent (split writes into session\split).</summary>
    private static string? FindSession(string folder)
    {
        foreach (string? candidate in new[] { folder, Path.GetDirectoryName(folder) })
        {
            if (candidate is null) continue;
            if (File.Exists(Path.Combine(candidate, SessionManifest.FileName))) return candidate;
        }
        return null;
    }

    private sealed class Audio(IAudioSource source) : IDisposable
    {
        public IAudioSource Source { get; } = source;

        public void Dispose() => (Source as IDisposable)?.Dispose();
    }

    private static Audio OpenAudio(string dir) => new(new SessionAudioSource(dir));

    private static short[] Read(Audio audio, List<long[]> parts)
    {
        long total = parts.Sum(p => p[1] - p[0]);
        var samples = new short[total * CaptureFormat.Channels];
        long at = 0;
        foreach (var p in parts)
        {
            for (long f = p[0]; f < p[1];)
            {
                int want = (int)Math.Min(65536, p[1] - f);
                int got = audio.Source.Read(f, samples.AsSpan((int)(at * CaptureFormat.Channels), want * CaptureFormat.Channels));
                if (got <= 0) break;
                f += got;
                at += got;
            }
        }
        return samples;
    }

    private static bool FfmpegAvailable()
    {
        try
        {
            using var p = Process.Start(new ProcessStartInfo("ffmpeg", "-version") { RedirectStandardOutput = true, UseShellExecute = false });
            p!.StandardOutput.ReadToEnd();
            p.WaitForExit();
            return p.ExitCode == 0;
        }
        catch (System.ComponentModel.Win32Exception)
        {
            return false;
        }
    }

    /// <summary>The MP3 decoded by FFmpeg, which trims the delay and padding its LAME tag records.</summary>
    private static short[] Decode(string path)
    {
        var start = new ProcessStartInfo("ffmpeg") { RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false };
        foreach (string arg in new[] { "-v", "error", "-i", path, "-f", "s16le", "-acodec", "pcm_s16le", "-ar", "44100", "-ac", "2", "-" })
            start.ArgumentList.Add(arg);
        using var process = Process.Start(start)!;
        var errors = process.StandardError.ReadToEndAsync();
        using var pcm = new MemoryStream();
        process.StandardOutput.BaseStream.CopyTo(pcm);
        process.WaitForExit();
        if (process.ExitCode != 0) throw new InvalidOperationException($"FFmpeg failed on {path}: {errors.Result.Trim()}");
        return MemoryMarshal.Cast<byte, short>(pcm.GetBuffer().AsSpan(0, (int)pcm.Length)).ToArray();
    }

    /// <summary>
    /// The lag (in frames) at which the decoded audio best matches the source, searched within ±2304 frames over the
    /// loudest second of the source; 0 means the decoder delay and encoder delay were both handled.
    /// </summary>
    private static (int Lag, double Correlation) BestLag(short[] source, short[] decoded)
    {
        int frames = Math.Min(source.Length, decoded.Length) / CaptureFormat.Channels;
        int window = Math.Min(CaptureFormat.SampleRate, frames - 2 * MaxLag);
        if (window < 4410) return (0, double.NaN);
        double[] x = Mono(source), y = Mono(decoded);
        int start = MaxLag;
        double loudest = -1;
        for (int s = MaxLag; s + window + MaxLag <= frames; s += CaptureFormat.SampleRate / 2)
        {
            double energy = 0;
            for (int i = 0; i < window; i++) energy += x[s + i] * x[s + i];
            if (energy > loudest) { loudest = energy; start = s; }
        }
        double xx = 0;
        for (int i = 0; i < window; i++) xx += x[start + i] * x[start + i];
        var correlation = new double[2 * MaxLag + 1];
        for (int lag = -MaxLag; lag <= MaxLag; lag++)
        {
            double xy = 0, yy = 0;
            for (int i = 0; i < window; i++)
            {
                double v = y[start + i + lag];
                xy += x[start + i] * v;
                yy += v * v;
            }
            correlation[lag + MaxLag] = xx > 0 && yy > 0 ? xy / Math.Sqrt(xx * yy) : 0;
        }
        // A steady tone matches itself a whole number of periods away just as well, so among lags that match as
        // well as the best one, the smallest is the answer.
        double best = correlation.Max();
        int bestLag = Enumerable.Range(-MaxLag, 2 * MaxLag + 1)
            .Where(lag => correlation[lag + MaxLag] >= best - 0.0005)
            .MinBy(Math.Abs);
        return (bestLag, correlation[bestLag + MaxLag]);
    }

    /// <summary>"+0.12", "-0.40" or "0.00", never "-0.00".</summary>
    private static string Signed(double value) =>
        (Math.Round(value, 2) + 0.0).ToString("+0.00;-0.00;0.00", System.Globalization.CultureInfo.InvariantCulture);

    private static double[] Mono(short[] stereo)
    {
        var mono = new double[stereo.Length / 2];
        for (int i = 0; i < mono.Length; i++) mono[i] = stereo[2 * i] + (double)stereo[2 * i + 1];
        return mono;
    }

    private static double LevelDb(short[] samples)
    {
        double sum = 0;
        foreach (short s in samples) sum += (double)s * s;
        double rms = Math.Sqrt(sum / Math.Max(1, samples.Length));
        return rms > 0 ? 20 * Math.Log10(rms / 32768) : double.NegativeInfinity;
    }
}
