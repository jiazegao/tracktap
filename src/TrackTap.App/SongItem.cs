using System.Windows.Media;
using TrackTap.Core.Hosting;
using TrackTap.Core.Library;
using TrackTap.Core.Metadata;
using TrackTap.Core.Monitoring;

namespace TrackTap.App;

/// <summary>One finished song in the main window's list.</summary>
public sealed class SongItem
{
    private static readonly Dictionary<SongMark, SolidColorBrush> MarkBrushes = new()
    {
        [SongMark.Complete] = Frozen(0x2E, 0x7D, 0x32),
        [SongMark.Altered] = Frozen(0x15, 0x65, 0xC0),
        [SongMark.Incomplete] = Frozen(0xB2, 0x6A, 0x00),
        [SongMark.Untitled] = Frozen(0x5E, 0x35, 0xB1),
        [SongMark.NotKept] = Frozen(0x75, 0x75, 0x75),
        [SongMark.Failed] = Frozen(0xC6, 0x28, 0x28),
    };

    public SongItem(ExportResult result)
        : this(
            result.Segment.Number,
            result.Tags.Title.Length > 0 ? result.Tags.Title : "Unknown",
            Line(result.Tags.Artist, result.Tags.Album),
            SongText.Length(result.Segment.Seconds),
            SongText.Mark(result),
            DetailOf(result),
            result.Path)
    {
    }

    private SongItem(int number, string title, string line, string length, SongMark mark, string detail, string? path)
    {
        Number = number;
        Title = title;
        ArtistLine = line;
        Length = length;
        Mark = mark;
        Detail = detail;
        Path = path;
    }

    public int Number { get; }
    public string Title { get; }
    public string ArtistLine { get; }
    public string Length { get; }
    public SongMark Mark { get; }
    public string MarkText => SongText.MarkText(Mark);
    public Brush MarkBrush => MarkBrushes[Mark];

    /// <summary>Why it isn't complete, and where it went: "Joined mid-song · _Incomplete\Artist - Title.mp3".</summary>
    public string Detail { get; }

    /// <summary>The MP3, if one was written.</summary>
    public string? Path { get; }

    public bool CanOpen => Path is not null;

    /// <summary>Counted in the window's "N songs saved": written during the current recording, not recovered.</summary>
    public bool CountsAsSaved { get; init; }

    private static string Line(string artist, string album) =>
        album.Length > 0 && artist.Length > 0 ? $"{artist}{TrackInfo.Separator}{album}" : artist.Length > 0 ? artist : album;

    private static string DetailOf(ExportResult r)
    {
        var parts = new List<string>();
        if (SongText.Reason(r) is { Length: > 0 } reason) parts.Add(reason);
        if (r.RelativePath is { } file) parts.Add(file);
        if (r.Lookup.Status == LookupStatus.Matched) parts.Add("tags completed by the lookup");
        return string.Join("  ·  ", parts);
    }

    private static SolidColorBrush Frozen(byte r, byte g, byte b)
    {
        var brush = new SolidColorBrush(Color.FromRgb(r, g, b));
        brush.Freeze();
        return brush;
    }

    /// <summary>Sample rows for --snapshot.</summary>
    internal static IEnumerable<SongItem> Demo() =>
    [
        new(5, "Harbor Player 2026-12-13 20.41.07", "", "1:26", SongMark.Untitled,
            @"The app named no track for this sound  ·  Harbor Player\Harbor Player 2026-12-13 20.41.07.mp3", @"C:\demo.mp3"),
        new(4, "Low Tide Lights", "The Paper Lanterns — Night Ferries", "0:31", SongMark.NotKept,
            "Not kept: incomplete and shorter than 30 s (shorter than the song (skipped?))", null),
        new(3, "Undertow", "The Paper Lanterns — Night Ferries", "4:12", SongMark.Altered,
            @"A pause was cut out  ·  The Paper Lanterns\Night Ferries\05 Undertow.mp3  ·  tags completed by the lookup", @"C:\demo.mp3"),
        new(2, "Glass Harbor", "The Paper Lanterns — Night Ferries", "3:34", SongMark.Complete,
            @"The Paper Lanterns\Night Ferries\03 Glass Harbor.mp3  ·  tags completed by the lookup", @"C:\demo.mp3"),
        new(1, "Paper Moons", "The Paper Lanterns — Night Ferries", "2:48", SongMark.Incomplete,
            @"Joined mid-song  ·  _Incomplete\The Paper Lanterns - Paper Moons.mp3", @"C:\demo.mp3"),
    ];
}
