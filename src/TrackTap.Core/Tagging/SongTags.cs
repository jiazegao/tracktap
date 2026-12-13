using TrackTap.Core.Monitoring;

namespace TrackTap.Core.Tagging;

/// <summary>
/// The tags an MP3 gets. The player gives the title, artist and album through Windows' media controls; the rest
/// come from the metadata lookup, and stay empty without it.
/// </summary>
public sealed record SongTags
{
    public string Title { get; init; } = "";
    public string Artist { get; init; } = "";
    public string Album { get; init; } = "";
    public string AlbumArtist { get; init; } = "";
    public int? TrackNumber { get; init; }
    public int? TrackCount { get; init; }
    public int? DiscNumber { get; init; }
    public int? DiscCount { get; init; }
    public int? Year { get; init; }
    public string Genre { get; init; } = "";
    public bool IsCompilation { get; init; }

    /// <summary>The fields the player gives for a track; no track gives empty tags.</summary>
    public static SongTags From(TrackInfo? track) => track is null || track.IsPlaceholder
        ? new SongTags()
        : new SongTags { Title = track.Title, Artist = track.Artist, Album = track.Album };

    public override string ToString()
    {
        var parts = new List<string> { $"\"{Title}\"", Artist, Album };
        if (AlbumArtist.Length > 0 && AlbumArtist != Artist) parts.Add($"album artist {AlbumArtist}");
        if (TrackNumber is { } t) parts.Add(TrackCount is { } tc ? $"track {t}/{tc}" : $"track {t}");
        if (DiscNumber is { } d && DiscCount is > 1) parts.Add($"disc {d}/{DiscCount}");
        if (Year is { } y) parts.Add(y.ToString(System.Globalization.CultureInfo.InvariantCulture));
        if (Genre.Length > 0) parts.Add(Genre);
        if (IsCompilation) parts.Add("compilation");
        return string.Join(", ", parts.Where(p => p.Length > 0));
    }
}
