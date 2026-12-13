using System.Text.Json;

namespace TrackTap.TestAlbum;

/// <summary>
/// The test album's ground truth: exact frame counts and click positions for every track. Written by
/// tools/TestAlbum and read by the console host (this file is shared between the two projects).
/// </summary>
public sealed class AlbumManifest
{
    public string Generator { get; set; } = "tools/TestAlbum";
    public DateTimeOffset CreatedUtc { get; set; }
    public int SampleRate { get; set; } = 44100;
    public int Channels { get; set; } = 2;
    public int BitsPerSample { get; set; } = 16;
    /// <summary>Value of each track's start click (its first sample).</summary>
    public double ClickAmplitude { get; set; }
    /// <summary>Value of each track's end click (the last sample of its tone, before any trailing silence).</summary>
    public double EndClickAmplitude { get; set; }
    public string Format { get; set; } = "alac";
    public List<ManifestTrack> Tracks { get; set; } = [];

    public static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
    };

    public static AlbumManifest Load(string path) =>
        JsonSerializer.Deserialize<AlbumManifest>(File.ReadAllText(path), JsonOptions)
        ?? throw new InvalidDataException($"Empty manifest: {path}");

    public void Save(string path) => File.WriteAllText(path, JsonSerializer.Serialize(this, JsonOptions));
}

public sealed class ManifestTrack
{
    /// <summary>The track's number in the test album (docs/architecture.md, "The test album").</summary>
    public int Id { get; set; }
    public string Title { get; set; } = "";
    public string Artist { get; set; } = "";
    public string Album { get; set; } = "";
    public string AlbumArtist { get; set; } = "";
    public int TrackNumber { get; set; }
    public int TrackCount { get; set; }
    public int Year { get; set; }
    public string Content { get; set; } = "";
    /// <summary>What follows the start click: "tone", "sweep" or "noise".</summary>
    public string Signature { get; set; } = "";
    public double? ToneHz { get; set; }
    /// <summary>Peak level of tones and sweeps, or RMS level of noise, in dBFS.</summary>
    public double LevelDbfs { get; set; }
    /// <summary>Total frames, including trailing silence.</summary>
    public long Frames { get; set; }
    /// <summary>Frame positions of the one-sample clicks.</summary>
    public long[] Clicks { get; set; } = [];
    public long SilenceFrames { get; set; }
    /// <summary>File names, relative to the manifest's folder.</summary>
    public string WavFile { get; set; } = "";
    public string EncodedFile { get; set; } = "";
    public string PcmSha256 { get; set; } = "";
}
