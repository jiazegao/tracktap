using System.Text;
using System.Text.Json;
using TrackTap.Core.Capture;
using TrackTap.Core.Library;
using TrackTap.Core.Segmenting;

namespace TrackTap.Core.Storage;

/// <summary>One line of segments.jsonl: a finished song, with where its audio is and how whole it is.</summary>
public sealed class SegmentRecord
{
    public const string FileName = "segments.jsonl";

    public int Number { get; set; }
    public string? Title { get; set; }
    public string? Artist { get; set; }
    public string? Album { get; set; }
    public string? ArtistLine { get; set; }
    public string Status { get; set; } = "";
    public List<string> Issues { get; set; } = [];
    public double Seconds { get; set; }
    public double? DurationSeconds { get; set; }
    public long StartFrame { get; set; }
    public long EndFrame { get; set; }
    public List<long[]> Parts { get; set; } = [];
    public long StartHns { get; set; }
    public long EndHns { get; set; }
    public string? WavFile { get; set; }
    public string? CoverFile { get; set; }
    public string? CoverSize { get; set; }

    public static SegmentRecord From(Segment s) => new()
    {
        Number = s.Number,
        Title = s.Track?.Title,
        Artist = s.Track?.Artist,
        Album = s.Track?.Album,
        ArtistLine = s.Track?.ArtistLine,
        Status = s.Status.ToString().ToLowerInvariant(),
        Issues = Enum.GetValues<SegmentIssues>().Where(i => i != SegmentIssues.None && s.Issues.HasFlag(i)).Select(i => i.ToString()).ToList(),
        Seconds = Math.Round(s.Seconds, 3),
        DurationSeconds = s.DurationSeconds,
        StartFrame = s.StartFrame,
        EndFrame = s.EndFrame,
        Parts = s.Parts.Select(p => new[] { p.Start, p.End }).ToList(),
        StartHns = s.StartHns,
        EndHns = s.EndHns,
    };

    private static readonly JsonSerializerOptions LineOptions = new(SessionManifest.JsonOptions) { WriteIndented = false };

    public string ToJson() => JsonSerializer.Serialize(this, LineOptions);

    public static List<SegmentRecord> ReadAll(string path) =>
        File.ReadLines(path).Where(l => l.Length > 0)
            .Select(l => JsonSerializer.Deserialize<SegmentRecord>(l, SessionManifest.JsonOptions)!)
            .ToList();
}

/// <summary>Writes finished segments as WAV files plus a segments.jsonl line each, for diagnostics (record --wav, split --wav).</summary>
public sealed class SegmentWavWriter(string directory)
{
    public string Directory { get; } = directory;

    /// <summary>Writes the segment's parts back to back as one WAV, and its cover if given; returns its record.</summary>
    public SegmentRecord Write(Segment segment, IAudioSource audio, byte[]? cover = null, string? coverSize = null)
    {
        System.IO.Directory.CreateDirectory(Directory);
        var record = SegmentRecord.From(segment);
        string stem = $"{segment.Number:000} {FileNames.CleanComponent(segment.Track?.Title ?? "Unknown", 100)}";
        string wavPath = Path.Combine(Directory, stem + ".wav");
        using (var wav = new PcmWavWriter(FileNames.Unused(wavPath)))
        {
            var buffer = new short[16384 * CaptureFormat.Channels];
            foreach (var part in segment.Parts)
            {
                for (long f = part.Start; f < part.End;)
                {
                    int want = (int)Math.Min(16384, part.End - f);
                    int got = audio.Read(f, buffer.AsSpan(0, want * CaptureFormat.Channels));
                    if (got == 0) break;
                    wav.Write(System.Runtime.InteropServices.MemoryMarshal.AsBytes(buffer.AsSpan(0, got * CaptureFormat.Channels)));
                    f += got;
                }
            }
            record.WavFile = Path.GetFileName(wav.Path);
        }
        if (cover is { Length: > 0 })
        {
            string coverPath = FileNames.Unused(Path.Combine(Directory, stem + CoverExtension(cover)));
            File.WriteAllBytes(coverPath, cover);
            record.CoverFile = Path.GetFileName(coverPath);
            record.CoverSize = coverSize;
        }
        File.AppendAllText(Path.Combine(Directory, SegmentRecord.FileName), record.ToJson() + "\n", new UTF8Encoding(false));
        return record;
    }

    private static string CoverExtension(byte[] image) =>
        image.Length >= 4 && image[0] == 0x89 && image[1] == 0x50 ? ".png" : image.Length >= 2 && image[0] == 0xFF && image[1] == 0xD8 ? ".jpg" : ".img";
}
