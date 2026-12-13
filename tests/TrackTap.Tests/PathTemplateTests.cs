using TrackTap.Core.Library;
using TrackTap.Core.Tagging;

namespace TrackTap.Tests;

public class PathTemplateTests
{
    private static readonly PathTemplate Library = PathTemplate.Parse(PathTemplate.DefaultLibrary);
    private static readonly PathTemplate Incomplete = PathTemplate.Parse(PathTemplate.DefaultIncomplete);

    private static readonly SongTags Looked = new()
    {
        Title = "Glass Harbor",
        Artist = "The Paper Lanterns",
        Album = "Night Ferries",
        AlbumArtist = "The Paper Lanterns",
        TrackNumber = 3,
        TrackCount = 11,
        DiscNumber = 1,
        DiscCount = 1,
    };

    private static readonly SongTags FromPlayer = new() { Title = "Glass Harbor", Artist = "The Paper Lanterns", Album = "Night Ferries" };

    [Fact]
    public void WithTheLookupASongGoesUnderItsAlbumArtistAndAlbum() =>
        Assert.Equal(["The Paper Lanterns", "Night Ferries", "03 Glass Harbor"], Library.Render(Looked));

    [Fact]
    public void AMultiDiscAlbumPrefixesTheDisc() =>
        Assert.Equal(["The Paper Lanterns", "Night Ferries", "2-05 Glass Harbor"],
            Library.Render(Looked with { DiscNumber = 2, DiscCount = 2, TrackNumber = 5 }));

    [Fact]
    public void ACompilationGoesUnderItsAlbumArtist() =>
        Assert.Equal(["Various Artists", "Harbor Lights", "12 Glass Harbor"],
            Library.Render(Looked with { AlbumArtist = "Various Artists", Album = "Harbor Lights", TrackNumber = 12 }));

    [Fact]
    public void WithoutTheLookupTheArtistAndAlbumMakeTheFolders() =>
        Assert.Equal(["The Paper Lanterns", "Night Ferries", "Glass Harbor"], Library.Render(FromPlayer));

    [Fact]
    public void WithoutAnAlbumItIsArtistDashTitle() =>
        Assert.Equal(["The Paper Lanterns - Glass Harbor"], Library.Render(FromPlayer with { Album = "" }));

    [Fact]
    public void WithOnlyATitleItIsTheTitle() =>
        Assert.Equal(["Glass Harbor"], Library.Render(new SongTags { Title = "Glass Harbor" }));

    [Fact]
    public void NothingKnownIsUnknown() => Assert.Equal(["Unknown"], Library.Render(new SongTags()));

    [Fact]
    public void TheOneFolderLayoutNamesSongsArtistDashTitle()
    {
        var flat = PathTemplate.Parse(PathTemplate.FlatLibrary);

        Assert.Equal(["The Paper Lanterns - Glass Harbor"], flat.Render(Looked));
        Assert.Equal(["Night & Day feat. Dawn - Dusk"], flat.Render(new SongTags { Title = "Dusk", Artist = "Night & Day feat. Dawn", Album = "Twilight" }));
        Assert.Equal(["AC_DC - Back In Black"], flat.Render(new SongTags { Title = "Back In Black", Artist = "AC/DC" }));
        Assert.Equal(["Glass Harbor"], flat.Render(new SongTags { Title = "Glass Harbor" }));
    }

    [Fact]
    public void IncompleteSongsGoFlatIntoTheirOwnFolder()
    {
        Assert.Equal(["_Incomplete", "The Paper Lanterns - Glass Harbor"], Incomplete.Render(Looked));
        Assert.Equal(["_Incomplete", "Unknown"], Incomplete.Render(new SongTags()));
    }

    [Theory]
    [InlineData("AC/DC", "Back\\In Black", "AC_DC", "Back_In Black")]
    [InlineData("Who?", "What: \"Live\" <1999>", "Who_", "What_ _Live_ _1999_")]
    [InlineData("  Spaces  ", "Vol. 2...", "Spaces", "Vol. 2")]
    [InlineData("Tab\tArtist", "Pipe|Album*", "Tab_Artist", "Pipe_Album_")]
    public void ForbiddenCharactersAreReplacedAndCantMakeFolders(string artist, string album, string artistFolder, string albumFolder) =>
        Assert.Equal([artistFolder, albumFolder, "Glass Harbor"], Library.Render(FromPlayer with { Artist = artist, Album = album }));

    [Theory]
    [InlineData("CON", "CON_")]
    [InlineData("nul", "nul_")]
    [InlineData("Com1", "Com1_")]
    [InlineData("LPT9.live", "LPT9_.live")]
    [InlineData("Console", "Console")]
    public void ReservedDeviceNamesGetAnUnderscore(string title, string name) =>
        Assert.Equal([name], Library.Render(new SongTags { Title = title }));

    [Fact]
    public void CustomTemplatesFormatNumbersAndDropEmptyOptionalParts()
    {
        var template = PathTemplate.Parse(@"{genre}\[{year} - ]{album}\{track:000}. {title}");
        Assert.Equal(["Pop", "2019 - Night Ferries", "003. Glass Harbor"], template.Render(Looked with { Genre = "Pop", Year = 2019 }));
        Assert.Equal(["Pop", "Night Ferries", "003. Glass Harbor"], template.Render(Looked with { Genre = "Pop" }));
        Assert.Null(template.Render(Looked)); // no genre and no alternative
    }

    [Theory]
    [InlineData("{artist}\\{nope}")]
    [InlineData("{artist")]
    [InlineData("artist}")]
    [InlineData("[{year} {album}")]
    [InlineData("{album}]")]
    [InlineData("{title} | ")]
    [InlineData("[{year}|{album}]")]
    public void BadTemplatesSayWhatIsWrong(string text) => Assert.Throws<FormatException>(() => PathTemplate.Parse(text));
}

public class FileNamesTests
{
    [Fact]
    public void LongNamesAreShortenedUntilThePathFits()
    {
        string root = @"C:\Users\someone\Music\Recorded";
        string longName = new('x', 120);
        var parts = FileNames.Fit(root, [longName, longName, longName], ".mp3");

        int total = root.Length + 1 + parts.Take(2).Sum(p => p.Length + 1) + parts[2].Length + FileNames.SuffixRoom.Length + ".mp3".Length;
        Assert.InRange(total, FileNames.MaxPath - 3, FileNames.MaxPath);
        Assert.Equal([72, 72, 72], parts.Select(p => p.Length)); // shortened evenly
    }

    [Fact]
    public void OnlyTheNamesThatAreTooLongAreShortened()
    {
        var parts = FileNames.Fit(@"C:\Music", ["Short Artist", new string('a', 120), new string('t', 120)], ".mp3");
        Assert.Equal("Short Artist", parts[0]);
        Assert.Equal(parts[1].Length, parts[2].Length);
    }

    [Fact]
    public void ShortPathsAreLeftAlone()
    {
        string[] parts = ["Artist", "Album", "01 Title"];
        Assert.Equal(parts, FileNames.Fit(@"C:\Music", parts, ".mp3"));
    }

    [Fact]
    public void ARootThatLeavesNoRoomIsAnError() =>
        Assert.Throws<PathTooLongException>(() => FileNames.Fit(@"C:\" + new string('r', 240), ["Artist", "Album", "Title"], ".mp3"));

    [Fact]
    public void TruncatingNeverSplitsASurrogatePair()
    {
        Assert.Equal("ab", FileNames.Truncate("ab\U0001F600", 3));
        Assert.Equal("ab\U0001F600", FileNames.Truncate("ab\U0001F600c", 4));
    }

    [Fact]
    public void TakenNamesGetANumber()
    {
        var taken = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { @"C:\M\Title.mp3", @"C:\M\Title (2).mp3" };
        Assert.Equal(@"C:\M\Title (3).mp3", FileNames.Unused(@"C:\M\Title.mp3", taken.Contains));
        Assert.Equal(@"C:\M\Other.mp3", FileNames.Unused(@"C:\M\Other.mp3", taken.Contains));
    }

    [Theory]
    [InlineData("...", "_")]
    [InlineData(" . ", "_")]
    [InlineData("", "_")]
    [InlineData("a\u0001b", "a_b")]
    public void EmptyOrInvisibleNamesBecomeAnUnderscore(string name, string clean) => Assert.Equal(clean, FileNames.CleanComponent(name));
}
