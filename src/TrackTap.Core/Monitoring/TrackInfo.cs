namespace TrackTap.Core.Monitoring;

/// <summary>What the recorded app says is playing, through Windows' media controls.</summary>
/// <param name="ArtistLine">The media controls' artist field as given. Some players put "artist — album" in it.</param>
public sealed record TrackInfo(string Title, string Artist, string Album, string ArtistLine)
{
    public const string Separator = " — ";

    /// <summary>Identifies the track for change detection. Two tracks can share a title, so the artist line is part of it.</summary>
    public string Key => $"{Title}\u001f{ArtistLine}";

    /// <summary>
    /// An entry without a title isn't a track: nothing is loaded. A title without an artist is one (a web video, a
    /// radio station, a player's "not playing" entry; that last one is silent, so it is dropped when it is cut).
    /// </summary>
    public bool IsPlaceholder => Title.Length == 0;

    public override string ToString() => IsPlaceholder ? "(nothing)" : ArtistLine.Length == 0 ? Title : $"{Title} — {ArtistLine}";

    /// <summary>
    /// From the media properties. A player that leaves the album empty and puts "artist — album" in the artist field
    /// has the line split; one that fills the album keeps its artist whole.
    /// </summary>
    public static TrackInfo From(string? title, string? artist, string? albumTitle)
    {
        string line = (artist ?? "").Trim();
        var (a, album) = Split(line);
        if (!string.IsNullOrWhiteSpace(albumTitle))
        {
            a = line;
            album = albumTitle.Trim();
        }
        return new TrackInfo((title ?? "").Trim(), a, album, line);
    }

    /// <summary>Splits "artist — album" at the first separator. Ambiguous when a name itself contains " — ".</summary>
    public static (string Artist, string Album) Split(string line)
    {
        int at = line.IndexOf(Separator, StringComparison.Ordinal);
        return at < 0 ? (line, "") : (line[..at].Trim(), line[(at + Separator.Length)..].Trim());
    }
}
