using TrackTap.Core.Monitoring;
using TrackTap.Core.Tagging;

namespace TrackTap.Core.Metadata;

/// <summary>What the lookup found for a track: the fields the player doesn't give (docs/architecture.md, "Metadata lookup").</summary>
public sealed record TrackMetadata
{
    public string Country { get; init; } = "";
    public long TrackId { get; init; }
    public long CollectionId { get; init; }
    public string TrackName { get; init; } = "";
    public string ArtistName { get; init; } = "";
    public string CollectionName { get; init; } = "";
    public string AlbumArtist { get; init; } = "";
    public int? TrackNumber { get; init; }
    public int? TrackCount { get; init; }
    public int? DiscNumber { get; init; }
    public int? DiscCount { get; init; }
    public int? Year { get; init; }
    public string Genre { get; init; } = "";
    public bool IsCompilation { get; init; }
    public double? Seconds { get; init; }

    /// <summary>
    /// The player's tags completed with these fields. The title stays the player's. The artist and album become
    /// the lookup's when its "artist — album" is exactly the line the player showed, which settles where an
    /// ambiguous line splits.
    /// </summary>
    public SongTags Complete(SongTags tags, TrackInfo track)
    {
        bool sameLine = TrackMatcher.Normalize($"{ArtistName}{TrackInfo.Separator}{CollectionName}") == TrackMatcher.Normalize(track.ArtistLine);
        return tags with
        {
            Artist = sameLine ? ArtistName : tags.Artist,
            Album = sameLine ? CollectionName : tags.Album,
            AlbumArtist = AlbumArtist,
            TrackNumber = TrackNumber,
            TrackCount = TrackCount,
            DiscNumber = DiscNumber,
            DiscCount = DiscCount,
            Year = Year,
            Genre = Genre,
            IsCompilation = IsCompilation,
        };
    }
}

public enum LookupStatus
{
    /// <summary>No lookup is configured, or the song has no track information.</summary>
    Off,
    Matched,
    NoMatch,

    /// <summary>The service couldn't be reached or answered with an error; nothing was cached.</summary>
    Failed,
}

/// <param name="Cached">True if no request was needed.</param>
/// <param name="Requests">Requests this lookup made.</param>
public sealed record LookupOutcome(LookupStatus Status, TrackMetadata? Metadata = null, string? Detail = null, bool Cached = false, int Requests = 0)
{
    public static LookupOutcome Off { get; } = new(LookupStatus.Off);

    public override string ToString() => Status switch
    {
        LookupStatus.Matched => $"matched{(Cached ? " from the cache" : $" ({Requests} request{(Requests == 1 ? "" : "s")})")}",
        LookupStatus.NoMatch => $"no match{(Cached ? " (cached)" : "")}{(Detail is null ? "" : $": {Detail}")}",
        LookupStatus.Failed => $"failed: {Detail}",
        _ => "off",
    };
}

/// <summary>Finds the fields the player doesn't give. Implementations are called from one thread at a time.</summary>
public interface ITrackLookup
{
    LookupOutcome Find(TrackInfo track, double? durationSeconds, CancellationToken cancel = default);
}
