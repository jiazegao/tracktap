using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace TrackTap.Core.Storage;

/// <summary>
/// The cover thumbnails SMTC gave during a recording, kept in the session folder (covers/ plus covers.jsonl), so a
/// session alone is enough to make its MP3s again offline. Each picture is stored once, named by its content.
/// </summary>
public sealed class SessionCovers
{
    public const string IndexFile = "covers.jsonl";
    public const string Folder = "covers";

    private readonly string _directory;
    private readonly Dictionary<string, string> _byTrack = new(StringComparer.Ordinal);

    public sealed class Entry
    {
        public long Hns { get; set; }

        /// <summary>The track's <see cref="Monitoring.TrackInfo.Key"/>.</summary>
        public string Key { get; set; } = "";

        /// <summary>The picture, relative to the session folder.</summary>
        public string File { get; set; } = "";

        public int? Width { get; set; }
        public int? Height { get; set; }
    }

    public SessionCovers(string sessionDirectory)
    {
        _directory = sessionDirectory;
    }

    public int Count => _byTrack.Count;

    /// <summary>Stores a track's cover and indexes it. Called on one thread (the recorder's).</summary>
    public void Save(long hns, string trackKey, byte[] image, int? width, int? height)
    {
        string name = Convert.ToHexStringLower(SHA256.HashData(image))[..16] + Extension(image);
        string relative = $"{Folder}/{name}";
        string path = Path.Combine(_directory, Folder, name);
        if (!File.Exists(path))
        {
            Directory.CreateDirectory(Path.Combine(_directory, Folder));
            File.WriteAllBytes(path, image);
        }
        _byTrack[trackKey] = path;
        var entry = new Entry { Hns = hns, Key = trackKey, File = relative, Width = width, Height = height };
        File.AppendAllText(Path.Combine(_directory, IndexFile), JsonSerializer.Serialize(entry, LineOptions) + "\n", new UTF8Encoding(false));
    }

    private static readonly JsonSerializerOptions LineOptions = new(SessionManifest.JsonOptions) { WriteIndented = false };

    /// <summary>The latest cover stored for a track, or null.</summary>
    public byte[]? For(string trackKey) =>
        _byTrack.TryGetValue(trackKey, out var path) && File.Exists(path) ? File.ReadAllBytes(path) : null;

    /// <summary>
    /// A recorded session's covers: its covers.jsonl, or for a session without one, the cover files written next to
    /// its segment WAVs (segments/segments.jsonl).
    /// </summary>
    public static SessionCovers Load(string sessionDirectory)
    {
        var covers = new SessionCovers(sessionDirectory);
        string index = Path.Combine(sessionDirectory, IndexFile);
        if (File.Exists(index))
        {
            foreach (string line in File.ReadLines(index))
            {
                if (line.Length == 0) continue;
                try
                {
                    var entry = JsonSerializer.Deserialize<Entry>(line, SessionManifest.JsonOptions);
                    if (entry is not null) covers._byTrack[entry.Key] = Path.Combine(sessionDirectory, entry.File.Replace('/', Path.DirectorySeparatorChar));
                }
                catch (JsonException)
                {
                    // A line cut short by a crash.
                }
            }
            return covers;
        }
        string segments = Path.Combine(sessionDirectory, "segments", SegmentRecord.FileName);
        if (File.Exists(segments))
        {
            foreach (var record in SegmentRecord.ReadAll(segments))
            {
                if (record.CoverFile is { } file && record.Title is not null && record.ArtistLine is not null)
                    covers._byTrack[$"{record.Title}\u001f{record.ArtistLine}"] = Path.Combine(sessionDirectory, "segments", file);
            }
        }
        return covers;
    }

    private static string Extension(byte[] image) =>
        image.Length >= 4 && image[0] == 0x89 && image[1] == 0x50 ? ".png" : image.Length >= 2 && image[0] == 0xFF && image[1] == 0xD8 ? ".jpg" : ".img";
}
