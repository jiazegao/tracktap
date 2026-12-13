using TrackTap.Core.Mp3;
using TrackTap.Core.Tagging;

namespace TrackTap.Tests;

public class Mp3TaggerTests
{
    private static readonly SongTags Full = new()
    {
        Title = "Glass Harbor",
        Artist = "The Paper Lanterns",
        Album = "Night Ferries",
        AlbumArtist = "The Paper Lanterns",
        TrackNumber = 3,
        TrackCount = 11,
        DiscNumber = 1,
        DiscCount = 2,
        Year = 2019,
        Genre = "Alternative",
    };

    [Fact]
    public void WritesEveryFieldAsId3v23()
    {
        using var dir = new TempDir();
        string path = dir.File("song.mp3");
        Signal.EncodeTone(path, 44100 * 2);
        var before = Mp3Info.Read(path);
        var cover = CoverArt.Prepare(TestImages.Jpeg(800, 800))!;

        Mp3Tagger.Write(path, Full, cover);

        var (tags, version, pictures, coverBytes) = Mp3Tagger.Read(path);
        Assert.Equal(Full, tags);
        Assert.Equal(3, version);
        Assert.Equal(1, pictures);
        Assert.Equal(cover.Bytes, coverBytes);

        var id3 = Id3Frames.Read(path);
        Assert.Equal(3, id3.Version);
        Assert.Equal(0, id3.Flags);
        Assert.Equal(["APIC", "TALB", "TCON", "TIT2", "TPE1", "TPE2", "TPOS", "TRCK", "TYER"], id3.Ids.Order(StringComparer.Ordinal));
        Assert.Equal("3/11", id3.Get("TRCK").Text);
        Assert.Equal("1/2", id3.Get("TPOS").Text);
        Assert.Equal("2019", id3.Get("TYER").Text);
        Assert.Equal("Alternative", id3.Get("TCON").Text);
        // Plain ASCII is written one byte per character.
        Assert.All(id3.Frames.Where(f => f.Id.StartsWith('T')), f => Assert.Equal(0, f.Encoding));

        // The audio is untouched: the Info frame is still the first frame after the tag.
        var after = Mp3Info.Read(path);
        Assert.Equal(3, after.Id3v2Version);
        Assert.Equal("Info", after.InfoTag);
        Assert.Equal(before.Samples, after.Samples);
        Assert.Equal(before.AudioFrames, after.AudioFrames);
        Assert.False(after.HasId3v1);
        Assert.Equal(0, after.TrailingBytes);
    }

    [Fact]
    public void TextThatIsNotAsciiIsUtf16()
    {
        using var dir = new TempDir();
        string path = dir.File("song.mp3");
        Signal.EncodeTone(path, 44100);
        var tags = new SongTags { Title = "测试标题", Artist = "テスト アーティスト", Album = "Café Ünïcode", Genre = "Pop" };

        Mp3Tagger.Write(path, tags, cover: null);

        Assert.Equal(tags, Mp3Tagger.Read(path).Tags);
        var id3 = Id3Frames.Read(path);
        Assert.Equal(1, id3.Get("TIT2").Encoding);
        Assert.Equal("测试标题", id3.Get("TIT2").Text);
        Assert.Equal(1, id3.Get("TPE1").Encoding);
        Assert.Equal(1, id3.Get("TALB").Encoding);
        Assert.Equal("Café Ünïcode", id3.Get("TALB").Text);
        Assert.Equal(0, id3.Get("TCON").Encoding);
        Assert.Equal("Pop", id3.Get("TCON").Text);
        Assert.DoesNotContain("APIC", id3.Ids);
    }

    [Fact]
    public void OnlyTheKnownFieldsAreWritten()
    {
        using var dir = new TempDir();
        string path = dir.File("song.mp3");
        Signal.EncodeTone(path, 44100);

        Mp3Tagger.Write(path, new SongTags { Title = "Glass Harbor", Artist = "The Paper Lanterns", Album = "Night Ferries" }, cover: null);

        Assert.Equal(["TALB", "TIT2", "TPE1"], Id3Frames.Read(path).Ids.Order(StringComparer.Ordinal));
    }

    [Fact]
    public void RetaggingReplacesTheWholeTag()
    {
        using var dir = new TempDir();
        string path = dir.File("song.mp3");
        Signal.EncodeTone(path, 44100);
        Mp3Tagger.Write(path, Full, CoverArt.Prepare(TestImages.Jpeg(300, 300)));

        Mp3Tagger.Write(path, new SongTags { Title = "Second", IsCompilation = true }, cover: null);

        var id3 = Id3Frames.Read(path);
        Assert.Equal(["TCMP", "TIT2"], id3.Ids.Order(StringComparer.Ordinal));
        Assert.Equal("1", id3.Get("TCMP").Text);
        Assert.True(Mp3Tagger.Read(path).Tags.IsCompilation);
        Assert.Equal(44100, Mp3Info.Read(path).Samples);
    }
}
