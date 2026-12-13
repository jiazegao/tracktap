using TrackTap.Core.Monitoring;

namespace TrackTap.Tests;

public class TrackInfoTests
{
    [Fact]
    public void AnArtistLineWithAnAlbumSplitsIntoArtistAndAlbum()
    {
        var info = TrackInfo.From("Tone A", "TrackTap Test Signals — TrackTap Test Album", "");
        Assert.Equal("TrackTap Test Signals", info.Artist);
        Assert.Equal("TrackTap Test Album", info.Album);
        Assert.Equal("TrackTap Test Signals — TrackTap Test Album", info.ArtistLine);
        Assert.False(info.IsPlaceholder);
    }

    [Fact]
    public void AFilledInAlbumFieldWins()
    {
        var info = TrackInfo.From("Song", "Artist — Not An Album", "Album");
        Assert.Equal("Artist — Not An Album", info.Artist);
        Assert.Equal("Album", info.Album);
    }

    [Fact]
    public void AnEntryWithoutATitleIsNotATrack()
    {
        Assert.True(TrackInfo.From("", "", "").IsPlaceholder);
        Assert.True(TrackInfo.From(null, "Someone", null).IsPlaceholder);
        Assert.True(TrackInfo.From("   ", null, null).IsPlaceholder);
    }

    [Fact]
    public void ATitleWithoutAnArtistIsATrack()
    {
        var video = TrackInfo.From("How Lighthouses Work", "", "");
        Assert.False(video.IsPlaceholder);
        Assert.Equal("", video.Artist);
        Assert.Equal("How Lighthouses Work", video.ToString());
    }

    [Fact]
    public void TheSameTitleOnTwoAlbumsIsTwoTracks()
    {
        var a = TrackInfo.From("Tone A", "TrackTap Test Signals — TrackTap Test Album", "");
        var b = TrackInfo.From("Tone A", "TrackTap Test Signals — TrackTap Test Album B", "");
        Assert.NotEqual(a.Key, b.Key);
    }
}
