using System.Text;
using System.Text.RegularExpressions;
using TrackTap.Core.Monitoring;

namespace TrackTap.Core.Metadata;

/// <summary>
/// Picks the catalogue entry that is the song that was played (docs/architecture.md, "Metadata lookup"). The match
/// is strict: names must be equal once normalized, so a song the catalogue names differently simply gets no extra tags.
/// </summary>
public static partial class TrackMatcher
{
    /// <summary>A length within this many seconds of SMTC's duration (whole seconds) counts as the same.</summary>
    public const double LengthTolerance = 2.0;

    /// <summary>
    /// Text for comparison: Unicode NFKC (full-width forms become ASCII), lower case, every kind of dash as "-",
    /// curly quotes as straight ones, and runs of white space as one space.
    /// </summary>
    public static string Normalize(string? text)
    {
        if (string.IsNullOrEmpty(text)) return "";
        string s = text.Normalize(NormalizationForm.FormKC).ToLowerInvariant();
        var builder = new StringBuilder(s.Length);
        bool pendingSpace = false;
        foreach (char c in s)
        {
            char m = c switch
            {
                '‐' or '‑' or '‒' or '–' or '—' or '―' or '−' or '﹘' => '-',
                '‘' or '’' or '‚' or '‛' or '′' or '`' or '´' => '\'',
                '“' or '”' or '„' or '‟' or '″' => '"',
                _ => c,
            };
            if (char.IsWhiteSpace(m))
            {
                pendingSpace = builder.Length > 0;
                continue;
            }
            if (pendingSpace) builder.Append(' ');
            pendingSpace = false;
            builder.Append(m);
        }
        return builder.ToString();
    }

    /// <summary>The normalized title without bracketed extras: "Song (feat. X) [Live]" → "song".</summary>
    public static string Core(string? title) => Normalize(Brackets().Replace(Normalize(title), " "));

    /// <summary>
    /// The best acceptable entry for <paramref name="track"/>, or null. The track number only means something on
    /// the album the song was played from, so the album has to match too. Acceptable: the title is equal (or equal
    /// without bracketed extras), and one of:
    /// <list type="bullet">
    /// <item>"artistName — collectionName" equals the player's whole artist line;</item>
    /// <item>the artist and the album are equal;</item>
    /// <item>the artist is equal, the album is equal without bracketed extras ("(Deluxe Edition)"), and the length is
    /// within 2 s;</item>
    /// <item>the player gave no album, the artist is equal and the length is within 2 s.</item>
    /// </list>
    /// Ties go to the closest length.
    /// </summary>
    public static ITunesItem? Pick(IEnumerable<ITunesItem> items, TrackInfo track, double? seconds)
    {
        string title = Normalize(track.Title), titleCore = Core(track.Title);
        string line = Normalize(track.ArtistLine), artist = Normalize(track.Artist), album = Normalize(track.Album), albumCore = Core(track.Album);
        ITunesItem? best = null;
        (int Score, double Difference) bestRank = (-1, double.MaxValue);
        foreach (var item in items)
        {
            if (item.TrackId == 0 || !string.Equals(item.Kind, "song", StringComparison.OrdinalIgnoreCase)) continue;
            bool titleExact = Normalize(item.TrackName) == title;
            if (!titleExact && (titleCore.Length == 0 || Core(item.TrackName) != titleCore)) continue;
            bool lineMatch = line.Length > 0 && Normalize($"{item.ArtistName}{TrackInfo.Separator}{item.CollectionName}") == line;
            bool artistMatch = artist.Length > 0 && Normalize(item.ArtistName) == artist;
            bool albumMatch = album.Length > 0 && Normalize(item.CollectionName) == album;
            bool albumCoreMatch = albumCore.Length > 0 && Core(item.CollectionName) == albumCore;
            double difference = seconds is { } s && item.TrackTimeMillis is { } ms ? Math.Abs(ms / 1000.0 - s) : double.MaxValue;
            bool lengthMatch = difference <= LengthTolerance;
            bool acceptable = lineMatch
                || (artistMatch && albumMatch)
                || (artistMatch && albumCoreMatch && lengthMatch)
                || (artistMatch && album.Length == 0 && lengthMatch);
            if (!acceptable) continue;
            int score = (lineMatch ? 8 : 0) + (titleExact ? 4 : 0) + (albumMatch ? 2 : 0) + (lengthMatch ? 1 : 0);
            if (score > bestRank.Score || (score == bestRank.Score && difference < bestRank.Difference))
            {
                best = item;
                bestRank = (score, difference);
            }
        }
        return best;
    }

    [GeneratedRegex(@"\s*[\(\[][^\)\]]*[\)\]]")]
    private static partial Regex Brackets();
}
