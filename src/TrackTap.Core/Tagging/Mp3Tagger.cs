using TagLib;
using TagLib.Id3v2;

namespace TrackTap.Core.Tagging;

/// <summary>
/// Writes an MP3's tags with TagLibSharp (docs/architecture.md, "Tags"): ID3v2.3 only, which older players and car
/// stereos read best; text frames in UTF-16 when they aren't plain ASCII; genres as text; one front cover.
/// </summary>
public static class Mp3Tagger
{
    private static readonly object Settings = new();
    private static bool _configured;

    /// <summary>Replaces every tag of the MP3 at <paramref name="path"/> with an ID3v2.3 tag holding these fields.</summary>
    public static void Write(string path, SongTags tags, CoverImage? cover)
    {
        Configure();
        using var file = TagLib.File.Create(path, "audio/mpeg", ReadStyle.None);
        file.RemoveTags(TagTypes.AllTags);
        var tag = (TagLib.Id3v2.Tag)file.GetTag(TagTypes.Id3v2, create: true);
        tag.Version = 3;
        tag.Title = Text(tags.Title);
        tag.Performers = List(tags.Artist);
        tag.Album = Text(tags.Album);
        tag.AlbumArtists = List(tags.AlbumArtist);
        // "3/11", as in the ID3 specification; TagLibSharp's own setters pad the number ("03/11").
        SetText(tag, "TRCK", Numbering(tags.TrackNumber, tags.TrackCount));
        SetText(tag, "TPOS", Numbering(tags.DiscNumber, tags.DiscCount));
        tag.Year = (uint)(tags.Year ?? 0);
        tag.Genres = List(tags.Genre);
        tag.IsCompilation = tags.IsCompilation;
        tag.Pictures = cover is null
            ? []
            : [new Picture(new ByteVector(cover.Bytes)) { Type = PictureType.FrontCover, MimeType = CoverImage.MimeType, Description = "" }];

        // Plain ASCII stays one byte per character (ISO-8859-1), which every reader handles; anything else is UTF-16.
        foreach (var frame in tag.GetFrames<TextInformationFrame>())
            frame.TextEncoding = frame.Text.All(IsAscii) ? StringType.Latin1 : StringType.UTF16;
        foreach (var frame in tag.GetFrames<AttachmentFrame>())
            frame.TextEncoding = StringType.Latin1;
        file.Save();
    }

    /// <summary>Reads the fields back, for checks.</summary>
    public static (SongTags Tags, int Version, int Pictures, byte[]? Cover) Read(string path)
    {
        using var file = TagLib.File.Create(path, "audio/mpeg", ReadStyle.None);
        var tag = file.GetTag(TagTypes.Id3v2, create: false) as TagLib.Id3v2.Tag;
        if (tag is null) return (new SongTags(), 0, 0, null);
        var tags = new SongTags
        {
            Title = tag.Title ?? "",
            Artist = tag.FirstPerformer ?? "",
            Album = tag.Album ?? "",
            AlbumArtist = tag.FirstAlbumArtist ?? "",
            TrackNumber = tag.Track == 0 ? null : (int)tag.Track,
            TrackCount = tag.TrackCount == 0 ? null : (int)tag.TrackCount,
            DiscNumber = tag.Disc == 0 ? null : (int)tag.Disc,
            DiscCount = tag.DiscCount == 0 ? null : (int)tag.DiscCount,
            Year = tag.Year == 0 ? null : (int)tag.Year,
            Genre = tag.FirstGenre ?? "",
            IsCompilation = tag.IsCompilation,
        };
        var front = tag.Pictures.FirstOrDefault(p => p.Type == PictureType.FrontCover) ?? tag.Pictures.FirstOrDefault();
        return (tags, tag.Version, tag.Pictures.Length, front?.Data.Data);
    }

    private static void Configure()
    {
        lock (Settings)
        {
            if (_configured) return;
            TagLib.Id3v2.Tag.DefaultVersion = 3;
            TagLib.Id3v2.Tag.ForceDefaultVersion = true;
            TagLib.Id3v2.Tag.DefaultEncoding = StringType.UTF16;
            TagLib.Id3v2.Tag.ForceDefaultEncoding = false;
            // "Pop", not "(13)": the ID3v1 genre numbers are a v1 relic some players show as is.
            TagLib.Id3v2.Tag.UseNumericGenres = false;
            _configured = true;
        }
    }

    private static string? Numbering(int? number, int? total) =>
        number is not > 0 ? null : total is > 0 ? $"{number}/{total}" : $"{number}";

    private static void SetText(TagLib.Id3v2.Tag tag, string id, string? text)
    {
        var ident = ByteVector.FromString(id, StringType.Latin1);
        if (text is null) tag.RemoveFrames(ident);
        else TextInformationFrame.Get(tag, ident, create: true).Text = [text];
    }

    private static string? Text(string value) => value.Length == 0 ? null : value;

    private static string[] List(string value) => value.Length == 0 ? [] : [value];

    private static bool IsAscii(string text) => text.All(c => c < 0x80);
}
