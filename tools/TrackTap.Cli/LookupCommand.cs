using TrackTap.Core.Metadata;
using TrackTap.Core.Monitoring;
using TrackTap.Core.Tagging;

namespace TrackTap.Cli;

/// <summary>
/// Tries the metadata lookup on one track, as the exporter would for a recorded song. It sends the title and the
/// "artist — album" line to Apple's iTunes Search API (unless the cache already has the answer).
/// </summary>
public static class LookupCommand
{
    public static int Run(Args a)
    {
        string title = a.Require("title");
        string line = a.Require("artist-line");
        double? seconds = a.Get("seconds") is null ? null : a.GetDouble("seconds", 0);
        var countries = (a.Get("country") ?? ITunesLookup.DefaultCountry())
            .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).Select(c => c.ToLowerInvariant()).ToList();
        string? cache = a.Flag("no-cache") ? null : a.Get("lookup-cache") ?? Path.Combine("artifacts", "lookup-cache");

        // Players that give one "artist — album" line use " — "; accept " - " typed at a prompt too.
        if (!line.Contains(TrackInfo.Separator, StringComparison.Ordinal) && line.Contains(" - ", StringComparison.Ordinal))
            line = line.Replace(" - ", TrackInfo.Separator, StringComparison.Ordinal);
        var track = TrackInfo.From(title, line, null);
        using var lookup = new ITunesLookup(new ITunesLookupOptions { Countries = countries, CacheDirectory = cache });
        var outcome = lookup.Find(track, seconds);

        Console.WriteLine($"Track     {track} (artist \"{track.Artist}\", album \"{track.Album}\"){(seconds is { } s ? $", {s:F0} s" : "")}");
        Console.WriteLine($"Storefront {string.Join(", ", countries)}; cache {cache ?? "off"}");
        Console.WriteLine($"Lookup    {outcome}");
        if (outcome.Metadata is { } m)
        {
            Console.WriteLine($"Found     \"{m.TrackName}\" by {m.ArtistName} on {m.CollectionName} (track id {m.TrackId}, album id {m.CollectionId}, {m.Country})");
            Console.WriteLine($"          album artist {m.AlbumArtist}; track {m.TrackNumber}/{m.TrackCount}; disc {m.DiscNumber}/{m.DiscCount}; " +
                              $"year {m.Year}; genre {m.Genre}; {(m.IsCompilation ? "compilation; " : "")}{m.Seconds:F1} s");
            Console.WriteLine($"Tags      {m.Complete(SongTags.From(track), track)}");
        }
        return outcome.Status == LookupStatus.Failed ? 1 : 0;
    }
}
