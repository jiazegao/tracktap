using System.Net;
using System.Text;
using System.Text.Json;
using TrackTap.Core.Metadata;
using TrackTap.Core.Monitoring;
using TrackTap.Core.Tagging;

namespace TrackTap.Tests;

/// <summary>A clock that only moves when told to (or when the lookup "sleeps").</summary>
internal sealed class ManualTime : TimeProvider
{
    public DateTimeOffset Now { get; set; } = new(2026, 12, 12, 12, 0, 0, TimeSpan.Zero);

    public override DateTimeOffset GetUtcNow() => Now;

    public void Sleep(TimeSpan span) => Now += span;
}

/// <summary>
/// A pretend iTunes Search API over a made-up catalogue: /search returns the songs whose title, without bracketed
/// extras, appears in the term (so "Glass Harbor" also finds "Glass Harbor (Live)"); /lookup returns an album and
/// its songs. Records every request.
/// </summary>
internal sealed class FakeITunes(ManualTime time) : HttpMessageHandler
{
    public sealed record Song(long TrackId, long CollectionId, string Title, string Artist, string Album, int Track, int Tracks,
        double Seconds = 200, int Disc = 1, int Discs = 1, string Genre = "Alternative", string Release = "2019-05-03T07:00:00Z");

    public sealed record Album(long CollectionId, string Artist, string Name, string Release = "2019-05-03T07:00:00Z", string Type = "Album", string Genre = "Alternative");

    public List<Song> Songs { get; } = [];

    public List<Album> Albums { get; } = [];

    public List<(DateTimeOffset At, Uri Uri, string UserAgent)> Requests { get; } = [];

    /// <summary>Statuses to answer with before answering normally.</summary>
    public Queue<HttpStatusCode> Failures { get; } = new();

    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var uri = request.RequestUri!;
        Requests.Add((time.GetUtcNow(), uri, request.Headers.UserAgent.ToString()));
        if (Failures.TryDequeue(out var status)) return Task.FromResult(new HttpResponseMessage(status));
        var query = System.Web.HttpUtility.ParseQueryString(uri.Query);
        List<object> results;
        if (uri.AbsolutePath == "/search")
        {
            string term = query["term"] ?? "";
            results = Songs.Where(s => term.Contains(TrackMatcher.Core(s.Title), StringComparison.OrdinalIgnoreCase)).Select(Track).ToList();
        }
        else
        {
            long id = long.Parse(query["id"]!, System.Globalization.CultureInfo.InvariantCulture);
            results = Albums.Where(a => a.CollectionId == id)
                .Select(a => (object)new { wrapperType = "collection", collectionType = a.Type, collectionId = a.CollectionId, artistName = a.Artist, collectionName = a.Name, releaseDate = a.Release, primaryGenreName = a.Genre })
                .Concat(Songs.Where(s => s.CollectionId == id).Select(Track)).ToList();
        }
        string body = JsonSerializer.Serialize(new { resultCount = results.Count, results });
        return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(body, Encoding.UTF8, "text/javascript") });
    }

    private static object Track(Song s) => new
    {
        wrapperType = "track",
        kind = "song",
        trackId = s.TrackId,
        collectionId = s.CollectionId,
        artistName = s.Artist,
        collectionName = s.Album,
        trackName = s.Title,
        trackNumber = s.Track,
        trackCount = s.Tracks,
        discNumber = s.Disc,
        discCount = s.Discs,
        trackTimeMillis = (long)(s.Seconds * 1000),
        primaryGenreName = s.Genre,
        releaseDate = s.Release,
        country = "USA",
    };
}

public class ITunesLookupTests : IDisposable
{
    private readonly ManualTime _time = new();
    private readonly FakeITunes _service;
    private readonly TempDir _cache = new();

    public ITunesLookupTests()
    {
        _service = new FakeITunes(_time);
        _service.Albums.Add(new FakeITunes.Album(100, "The Paper Lanterns", "Night Ferries"));
        _service.Songs.Add(new FakeITunes.Song(1001, 100, "Glass Harbor", "The Paper Lanterns", "Night Ferries", 3, 11, Seconds: 214));
        _service.Songs.Add(new FakeITunes.Song(1002, 100, "Low Tide Lights", "The Paper Lanterns", "Night Ferries", 4, 11, Seconds: 187));
        // The same song on a compilation, and a live version on another album.
        _service.Albums.Add(new FakeITunes.Album(200, "Various Artists", "Harbor Songs", Release: "2021-01-01T08:00:00Z", Type: "Compilation"));
        _service.Songs.Add(new FakeITunes.Song(2001, 200, "Glass Harbor", "The Paper Lanterns", "Harbor Songs", 12, 20, Seconds: 214));
        _service.Albums.Add(new FakeITunes.Album(300, "The Paper Lanterns", "Live at the Pier"));
        _service.Songs.Add(new FakeITunes.Song(3001, 300, "Glass Harbor (Live)", "The Paper Lanterns", "Live at the Pier", 1, 9, Seconds: 260));
    }

    public void Dispose() => _cache.Dispose();

    private ITunesLookup Lookup(string? cache = "", string[]? countries = null) => new(
        new ITunesLookupOptions { Countries = countries ?? ["us"], CacheDirectory = cache == "" ? _cache.Path : cache },
        _service, _time, _time.Sleep);

    private static TrackInfo Track(string title, string line) => TrackInfo.From(title, line, null);

    [Fact]
    public void FindsTheSongOnTheAlbumThePlayerShowedAndCompletesItsTags()
    {
        using var lookup = Lookup();
        var track = Track("Glass Harbor", "The Paper Lanterns — Night Ferries");

        var outcome = lookup.Find(track, 214);

        Assert.Equal(LookupStatus.Matched, outcome.Status);
        Assert.Equal(2, outcome.Requests); // the search, then the album
        var m = outcome.Metadata!;
        Assert.Equal((1001L, 100L), (m.TrackId, m.CollectionId));
        var tags = m.Complete(SongTags.From(track), track);
        Assert.Equal(new SongTags
        {
            Title = "Glass Harbor", Artist = "The Paper Lanterns", Album = "Night Ferries", AlbumArtist = "The Paper Lanterns",
            TrackNumber = 3, TrackCount = 11, DiscNumber = 1, DiscCount = 1, Year = 2019, Genre = "Alternative",
        }, tags);
    }

    [Fact]
    public void SendsOnlyTheTitleArtistAndStorefront()
    {
        using var lookup = Lookup();
        lookup.Find(Track("Glass Harbor", "The Paper Lanterns — Night Ferries"), 214);

        var search = _service.Requests[0];
        Assert.Equal("itunes.apple.com", search.Uri.Host);
        var query = System.Web.HttpUtility.ParseQueryString(search.Uri.Query);
        Assert.Equal("Glass Harbor The Paper Lanterns", query["term"]);
        Assert.Equal(["term", "country", "media", "entity", "limit"], query.AllKeys.Select(k => k ?? ""));
        Assert.Equal(("us", "music", "song"), (query["country"], query["media"], query["entity"]));
        Assert.Equal(ITunesLookup.UserAgent, search.UserAgent);
    }

    [Fact]
    public void ACompilationTrackGetsTheCompilationsAlbumArtist()
    {
        using var lookup = Lookup();
        var track = Track("Glass Harbor", "The Paper Lanterns — Harbor Songs");

        var m = lookup.Find(track, 214).Metadata!;

        Assert.Equal((2001L, "Various Artists", true, 2021, 12), (m.TrackId, m.AlbumArtist, m.IsCompilation, m.Year, m.TrackNumber));
    }

    [Fact]
    public void LaterSongsOfTheSameAlbumNeedNoRequest()
    {
        using var lookup = Lookup();
        lookup.Find(Track("Glass Harbor", "The Paper Lanterns — Night Ferries"), 214);

        var outcome = lookup.Find(Track("Low Tide Lights", "The Paper Lanterns — Night Ferries"), 187);

        Assert.Equal((LookupStatus.Matched, 0, true), (outcome.Status, outcome.Requests, outcome.Cached));
        Assert.Equal(4, outcome.Metadata!.TrackNumber);
        Assert.Equal(2, _service.Requests.Count);
    }

    [Fact]
    public void AnswersAreKeptOnDiskForTheNextRun()
    {
        using (var first = Lookup()) first.Find(Track("Glass Harbor", "The Paper Lanterns — Night Ferries"), 214);
        int requests = _service.Requests.Count;

        using var second = Lookup();
        var outcome = second.Find(Track("Glass Harbor", "The Paper Lanterns — Night Ferries"), 214);

        Assert.Equal((LookupStatus.Matched, 0), (outcome.Status, outcome.Requests));
        Assert.Equal(requests, _service.Requests.Count);
    }

    [Fact]
    public void NoMatchIsBelievedForAWeek()
    {
        using var lookup = Lookup();
        var track = Track("Tone A", "TrackTap Test — Test Album");

        Assert.Equal((LookupStatus.NoMatch, 1), (lookup.Find(track, 32).Status, _service.Requests.Count));
        _time.Now += TimeSpan.FromDays(6);
        Assert.Equal((LookupStatus.NoMatch, true), (lookup.Find(track, 32).Status, lookup.Find(track, 32).Cached));
        Assert.Single(_service.Requests);
        _time.Now += TimeSpan.FromDays(2);
        Assert.Equal(LookupStatus.NoMatch, lookup.Find(track, 32).Status);
        Assert.Equal(2, _service.Requests.Count);
    }

    [Fact]
    public void TheWholeLineSettlesAnAmbiguousSplit()
    {
        // The artist's name contains " — ", so the player's line splits in the wrong place.
        _service.Albums.Add(new FakeITunes.Album(400, "Night — Day", "Twilight"));
        _service.Songs.Add(new FakeITunes.Song(4001, 400, "Dusk", "Night — Day", "Twilight", 1, 8));
        using var lookup = Lookup();
        var track = Track("Dusk", "Night — Day — Twilight");
        Assert.Equal(("Night", "Day — Twilight"), (track.Artist, track.Album));

        var tags = lookup.Find(track, 200).Metadata!.Complete(SongTags.From(track), track);

        Assert.Equal(("Night — Day", "Twilight"), (tags.Artist, tags.Album));
    }

    [Fact]
    public void NamesWithoutTheirExtrasMatchWhenTheArtistAndLengthDo()
    {
        _service.Albums.Add(new FakeITunes.Album(500, "The Paper Lanterns", "Night Ferries (Deluxe Edition)"));
        _service.Songs.Add(new FakeITunes.Song(5001, 500, "Undertow (2020 Remaster)", "The Paper Lanterns", "Night Ferries (Deluxe Edition)", 13, 15, Seconds: 241));
        // Separate lookups: a search's answer is cached by title and line, which normally means one song and one length.
        using var nearLookup = Lookup(cache: null);
        using var farLookup = Lookup(cache: null);

        var near = nearLookup.Find(Track("Undertow", "The Paper Lanterns — Night Ferries"), 240);
        var far = farLookup.Find(Track("Undertow", "The Paper Lanterns — Night Ferries"), 120);

        Assert.Equal(LookupStatus.Matched, near.Status);
        Assert.Equal(5001, near.Metadata!.TrackId);
        Assert.Equal(LookupStatus.NoMatch, far.Status);
    }

    [Fact]
    public void TheSameSongOnAnotherAlbumIsNotAMatch()
    {
        // Its track number, album artist and year belong to that other album.
        using var lookup = Lookup();
        Assert.Equal(LookupStatus.NoMatch, lookup.Find(Track("Glass Harbor", "The Paper Lanterns — Some Other Album"), 214).Status);
    }

    [Fact]
    public void WithoutAnAlbumTheArtistAndLengthDecide()
    {
        using var far = Lookup(cache: null);
        using var near = Lookup(cache: null);

        Assert.Equal(LookupStatus.NoMatch, far.Find(Track("Glass Harbor", "The Paper Lanterns"), 300).Status);
        Assert.Equal(LookupStatus.Matched, near.Find(Track("Glass Harbor", "The Paper Lanterns"), 213).Status);
    }

    [Fact]
    public void ADifferentArtistIsNotAMatch()
    {
        using var lookup = Lookup();
        Assert.Equal(LookupStatus.NoMatch, lookup.Find(Track("Glass Harbor", "Someone Else — Night Ferries"), 214).Status);
    }

    [Fact]
    public void RequestsAreSpacedAtLeast32SecondsApart()
    {
        using var lookup = Lookup(cache: null);
        lookup.Find(Track("Glass Harbor", "The Paper Lanterns — Night Ferries"), 214);
        lookup.Find(Track("Glass Harbor", "The Paper Lanterns — Harbor Songs"), 214);

        var times = _service.Requests.Select(r => r.At).ToList();
        Assert.Equal(4, times.Count);
        for (int i = 1; i < times.Count; i++) Assert.True(times[i] - times[i - 1] >= TimeSpan.FromSeconds(3.2), $"request {i}");
    }

    [Fact]
    public void ABusyServiceIsRetriedOnceAfterAMinute()
    {
        _service.Failures.Enqueue(HttpStatusCode.ServiceUnavailable);
        using var lookup = Lookup();

        var outcome = lookup.Find(Track("Glass Harbor", "The Paper Lanterns — Night Ferries"), 214);

        Assert.Equal(LookupStatus.Matched, outcome.Status);
        Assert.True(_service.Requests[1].At - _service.Requests[0].At >= TimeSpan.FromSeconds(60));
    }

    [Fact]
    public void AFailureIsReportedAndNotCached()
    {
        _service.Failures.Enqueue(HttpStatusCode.TooManyRequests);
        _service.Failures.Enqueue(HttpStatusCode.TooManyRequests);
        using var lookup = Lookup();
        var track = Track("Glass Harbor", "The Paper Lanterns — Night Ferries");

        var failed = lookup.Find(track, 214);
        var retried = lookup.Find(track, 214);

        Assert.Equal(LookupStatus.Failed, failed.Status);
        Assert.Contains("429", failed.Detail);
        Assert.Equal(LookupStatus.Matched, retried.Status);
    }

    [Fact]
    public void OtherStorefrontsAreTriedInOrder()
    {
        using var lookup = Lookup(countries: ["cn", "us"]);
        // The fake has one catalogue, so the first storefront matches; both are asked when nothing matches.
        lookup.Find(Track("Nothing Like It", "Nobody — Nowhere"), 100);

        var countries = _service.Requests.Select(r => System.Web.HttpUtility.ParseQueryString(r.Uri.Query)["country"] ?? "").ToList();
        Assert.Equal(["cn", "us"], countries);
    }

    [Fact]
    public void ATrackWithoutAnArtistIsNeverLookedUp()
    {
        // A web video or a radio station has a title only; it can't be matched, so nothing is sent.
        using var lookup = Lookup();
        Assert.Equal(LookupStatus.Off, lookup.Find(Track("How Lighthouses Work", ""), 240).Status);
        Assert.Equal(LookupStatus.Off, lookup.Find(Track("", ""), null).Status);
        Assert.Empty(_service.Requests);
    }

    [Fact]
    public void NormalizingIgnoresWidthCaseDashesQuotesAndSpacing()
    {
        Assert.Equal(TrackMatcher.Normalize("Don't Stop — ＡＢＣ  Live"), TrackMatcher.Normalize("don’t  stop – abc live"));
        Assert.Equal("song", TrackMatcher.Core("Song (feat. Someone) [2011 Remaster]"));
        Assert.Equal("歌", TrackMatcher.Core("歌（Live）"));
    }
}
