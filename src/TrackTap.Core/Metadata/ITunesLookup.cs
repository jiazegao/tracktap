using System.Globalization;
using System.Net;
using System.Text.Json;
using System.Text.Json.Serialization;
using TrackTap.Core.Monitoring;

namespace TrackTap.Core.Metadata;

/// <summary>One entry of an iTunes Search API answer: a song ("track") or an album ("collection").</summary>
public sealed class ITunesItem
{
    public string? WrapperType { get; set; }
    public string? Kind { get; set; }
    public long TrackId { get; set; }
    public long CollectionId { get; set; }
    public string? ArtistName { get; set; }
    public string? CollectionName { get; set; }

    /// <summary>Not in Apple's field list, but present on compilation tracks.</summary>
    public string? CollectionArtistName { get; set; }

    public string? TrackName { get; set; }
    public int? TrackNumber { get; set; }
    public int? TrackCount { get; set; }
    public int? DiscNumber { get; set; }
    public int? DiscCount { get; set; }

    /// <summary>Not in Apple's field list, but present, such as "2019-05-03T07:00:00Z".</summary>
    public string? ReleaseDate { get; set; }

    public string? PrimaryGenreName { get; set; }
    public long? TrackTimeMillis { get; set; }

    /// <summary>On an album: "Album" or "Compilation".</summary>
    public string? CollectionType { get; set; }

    public string? Country { get; set; }
}

public sealed class ITunesLookupOptions
{
    /// <summary>Storefronts to search, in order (ISO 3166 two-letter codes).</summary>
    public IReadOnlyList<string> Countries { get; init; } = [ITunesLookup.DefaultCountry()];

    /// <summary>Where answers are kept between runs; null keeps them only in memory.</summary>
    public string? CacheDirectory { get; init; }

    /// <summary>Apple allows about 20 calls a minute.</summary>
    public TimeSpan MinInterval { get; init; } = TimeSpan.FromSeconds(3.2);

    /// <summary>The wait after HTTP 403, 429 or 503 before the one retry.</summary>
    public TimeSpan BackOff { get; init; } = TimeSpan.FromSeconds(60);

    public TimeSpan Timeout { get; init; } = TimeSpan.FromSeconds(10);

    /// <summary>How long "no match" is believed; matches and albums are kept indefinitely.</summary>
    public TimeSpan NoMatchLifetime { get; init; } = TimeSpan.FromDays(7);

    public int SearchLimit { get; init; } = 25;

    public string BaseUrl { get; init; } = "https://itunes.apple.com";
}

/// <summary>
/// The metadata lookup on Apple's iTunes Search API (docs/architecture.md, "Metadata lookup"): a song search, then one
/// album lookup per album, which also gives the album's other tracks so its later songs need no request. Answers
/// are cached on disk. Sends only the title and "artist — album" line, with a generic User-Agent. Calls are
/// synchronous (the exporter's worker thread makes them) and spaced at least 3.2 s apart.
/// </summary>
public sealed class ITunesLookup : ITrackLookup, IDisposable
{
    public const string UserAgent = "TrackTap/0.6";

    private static readonly JsonSerializerOptions Json = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        NumberHandling = JsonNumberHandling.AllowReadingFromString,
    };

    private readonly ITunesLookupOptions _options;
    private readonly HttpClient _http;
    private readonly TimeProvider _time;
    private readonly Action<TimeSpan> _sleep;
    private readonly LookupCache _cache;
    private readonly object _lock = new();
    private DateTimeOffset _nextRequest = DateTimeOffset.MinValue;

    /// <param name="handler">For tests: answers requests instead of the network.</param>
    /// <param name="time">For tests: the clock.</param>
    /// <param name="sleep">For tests: how waiting is done.</param>
    public ITunesLookup(ITunesLookupOptions options, HttpMessageHandler? handler = null, TimeProvider? time = null, Action<TimeSpan>? sleep = null)
    {
        _options = options;
        _http = handler is null ? new HttpClient() : new HttpClient(handler, disposeHandler: false);
        _http.Timeout = options.Timeout;
        _http.DefaultRequestHeaders.UserAgent.ParseAdd(UserAgent);
        _time = time ?? TimeProvider.System;
        _sleep = sleep ?? Thread.Sleep;
        _cache = new LookupCache(options.CacheDirectory, Json);
    }

    /// <summary>Requests made so far.</summary>
    public int Requests { get; private set; }

    /// <summary>Windows' home region (Settings › Time and language › Region), else the culture's region, else "us".</summary>
    public static string DefaultCountry()
    {
        try
        {
            string region = Windows.System.UserProfile.GlobalizationPreferences.HomeGeographicRegion;
            if (region.Length == 2 && region.All(char.IsAsciiLetter)) return region.ToLowerInvariant();
        }
        catch (Exception)
        {
            // Not available in this process; fall back.
        }
        string culture = RegionInfo.CurrentRegion.TwoLetterISORegionName;
        return culture.Length == 2 && culture.All(char.IsAsciiLetter) ? culture.ToLowerInvariant() : "us";
    }

    public LookupOutcome Find(TrackInfo track, double? durationSeconds, CancellationToken cancel = default)
    {
        if (track.IsPlaceholder) return new LookupOutcome(LookupStatus.Off, Detail: "no track information");
        // A title alone (a web video, a radio station) can't be matched to a song, so it is never sent.
        if (track.Artist.Trim().Length == 0) return new LookupOutcome(LookupStatus.Off, Detail: "no artist to look up");
        lock (_lock)
        {
            int before = Requests;
            try
            {
                foreach (string country in _options.Countries)
                {
                    var found = FindIn(country.ToLowerInvariant(), track, durationSeconds, cancel);
                    if (found is not null) return new LookupOutcome(LookupStatus.Matched, found, Cached: Requests == before, Requests: Requests - before);
                }
                return new LookupOutcome(LookupStatus.NoMatch, Cached: Requests == before, Requests: Requests - before);
            }
            catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or JsonException or LookupException or IOException)
            {
                string detail = ex is TaskCanceledException && !cancel.IsCancellationRequested ? "timed out" : ex.Message;
                return new LookupOutcome(LookupStatus.Failed, Detail: detail, Requests: Requests - before);
            }
        }
    }

    private TrackMetadata? FindIn(string country, TrackInfo track, double? seconds, CancellationToken cancel)
    {
        // A song of an album looked up before needs no request.
        if (_cache.FindInAlbums(country, track, seconds) is { } known) return Metadata(country, known.Item, known.Album);

        string key = LookupCache.SearchKey(country, track);
        if (!_cache.TryGetSearch(key, _time.GetUtcNow(), _options.NoMatchLifetime, out var item))
        {
            string term = track.Artist.Length > 0 ? $"{track.Title} {track.Artist}" : track.Title;
            var answer = Get($"{_options.BaseUrl}/search?term={Uri.EscapeDataString(term)}&country={country}&media=music&entity=song&limit={_options.SearchLimit}", cancel);
            item = TrackMatcher.Pick(answer.Results, track, seconds);
            _cache.PutSearch(key, item, _time.GetUtcNow());
        }
        if (item is null) return null;

        var album = _cache.GetAlbum(country, item.CollectionId);
        if (album is null && item.CollectionId != 0)
        {
            var answer = Get($"{_options.BaseUrl}/lookup?id={item.CollectionId}&country={country}&entity=song&limit=200", cancel);
            album = new LookupCache.Album
            {
                Country = country,
                CollectionId = item.CollectionId,
                Collection = answer.Results.FirstOrDefault(r => r.WrapperType == "collection"),
                Tracks = answer.Results.Where(r => r.WrapperType == "track").ToList(),
                FetchedUtc = _time.GetUtcNow(),
            };
            _cache.PutAlbum(album);
        }
        return Metadata(country, item, album);
    }

    private static TrackMetadata Metadata(string country, ITunesItem item, LookupCache.Album? album)
    {
        var collection = album?.Collection;
        return new TrackMetadata
        {
            Country = country,
            TrackId = item.TrackId,
            CollectionId = item.CollectionId,
            TrackName = item.TrackName ?? "",
            ArtistName = item.ArtistName ?? "",
            CollectionName = item.CollectionName ?? "",
            AlbumArtist = collection?.ArtistName ?? item.CollectionArtistName ?? item.ArtistName ?? "",
            TrackNumber = item.TrackNumber,
            TrackCount = item.TrackCount,
            DiscNumber = item.DiscNumber,
            DiscCount = item.DiscCount,
            Year = Year(collection?.ReleaseDate) ?? Year(item.ReleaseDate),
            Genre = item.PrimaryGenreName ?? collection?.PrimaryGenreName ?? "",
            IsCompilation = string.Equals(collection?.CollectionType, "Compilation", StringComparison.OrdinalIgnoreCase),
            Seconds = item.TrackTimeMillis / 1000.0,
        };
    }

    private static int? Year(string? date) =>
        date is { Length: >= 4 } && int.TryParse(date.AsSpan(0, 4), NumberStyles.None, CultureInfo.InvariantCulture, out int year) && year > 0 ? year : null;

    private sealed class Answer
    {
        public int ResultCount { get; set; }
        public List<ITunesItem> Results { get; set; } = [];
    }

    private Answer Get(string url, CancellationToken cancel)
    {
        for (int attempt = 0; ; attempt++)
        {
            WaitTurn();
            Requests++;
            using var response = _http.GetAsync(url, cancel).GetAwaiter().GetResult();
            if (attempt == 0 && response.StatusCode is HttpStatusCode.Forbidden or HttpStatusCode.TooManyRequests or HttpStatusCode.ServiceUnavailable)
            {
                _nextRequest = _time.GetUtcNow() + _options.BackOff;
                continue;
            }
            if (!response.IsSuccessStatusCode)
                throw new LookupException($"HTTP {(int)response.StatusCode} from {new Uri(url).Host}");
            string body = response.Content.ReadAsStringAsync(cancel).GetAwaiter().GetResult();
            return JsonSerializer.Deserialize<Answer>(body, Json) ?? throw new LookupException($"an empty answer from {new Uri(url).Host}");
        }
    }

    private void WaitTurn()
    {
        var now = _time.GetUtcNow();
        if (_nextRequest > now) _sleep(_nextRequest - now);
        _nextRequest = _time.GetUtcNow() + _options.MinInterval;
    }

    public void Dispose() => _http.Dispose();
}

public sealed class LookupException(string message) : Exception(message);

/// <summary>
/// The lookup's answers on disk (docs/architecture.md, "Metadata lookup"): searches and albums as JSON lines, read once at
/// start, appended as they come. Later lines win.
/// </summary>
internal sealed class LookupCache
{
    public const string SearchFile = "itunes-searches.jsonl";
    public const string AlbumFile = "itunes-albums.jsonl";

    public sealed class Search
    {
        public string Key { get; set; } = "";
        public DateTimeOffset Utc { get; set; }

        /// <summary>The matched song, or null for "no match".</summary>
        public ITunesItem? Item { get; set; }
    }

    public sealed class Album
    {
        public string Country { get; set; } = "";
        public long CollectionId { get; set; }
        public ITunesItem? Collection { get; set; }
        public List<ITunesItem> Tracks { get; set; } = [];
        public DateTimeOffset FetchedUtc { get; set; }
    }

    private readonly string? _directory;
    private readonly JsonSerializerOptions _json;
    private readonly Dictionary<string, Search> _searches = new(StringComparer.Ordinal);
    private readonly Dictionary<(string Country, long Id), Album> _albums = [];
    private readonly Dictionary<string, List<(ITunesItem Item, Album Album)>> _tracksByTitle = new(StringComparer.Ordinal);

    public LookupCache(string? directory, JsonSerializerOptions json)
    {
        _directory = directory;
        _json = new JsonSerializerOptions(json) { WriteIndented = false };
        if (directory is null) return;
        foreach (var search in ReadLines<Search>(SearchFile)) _searches[search.Key] = search;
        foreach (var album in ReadLines<Album>(AlbumFile)) Add(album);
    }

    public static string SearchKey(string country, TrackInfo track) =>
        $"{country}\u001f{TrackMatcher.Normalize(track.Title)}\u001f{TrackMatcher.Normalize(track.ArtistLine)}";

    public bool TryGetSearch(string key, DateTimeOffset now, TimeSpan noMatchLifetime, out ITunesItem? item)
    {
        item = null;
        if (!_searches.TryGetValue(key, out var search)) return false;
        if (search.Item is null && now - search.Utc >= noMatchLifetime) return false;
        item = search.Item;
        return true;
    }

    public void PutSearch(string key, ITunesItem? item, DateTimeOffset now)
    {
        var search = new Search { Key = key, Utc = now, Item = item };
        _searches[key] = search;
        Append(SearchFile, search);
    }

    public Album? GetAlbum(string country, long collectionId) => _albums.GetValueOrDefault((country, collectionId));

    public void PutAlbum(Album album)
    {
        Add(album);
        Append(AlbumFile, album);
    }

    /// <summary>The song among the tracks of albums already looked up, if one matches.</summary>
    public (ITunesItem Item, Album Album)? FindInAlbums(string country, TrackInfo track, double? seconds)
    {
        if (!_tracksByTitle.TryGetValue(TitleKey(country, track.Title), out var candidates)) return null;
        var item = TrackMatcher.Pick(candidates.Select(c => c.Item), track, seconds);
        return item is null ? null : candidates.First(c => ReferenceEquals(c.Item, item));
    }

    private void Add(Album album)
    {
        _albums[(album.Country, album.CollectionId)] = album;
        foreach (var item in album.Tracks)
        {
            string key = TitleKey(album.Country, item.TrackName);
            if (!_tracksByTitle.TryGetValue(key, out var list)) _tracksByTitle[key] = list = [];
            list.RemoveAll(c => c.Item.TrackId == item.TrackId);
            list.Add((item, album));
        }
    }

    private static string TitleKey(string country, string? title) => $"{country}\u001f{TrackMatcher.Core(title)}";

    private IEnumerable<T> ReadLines<T>(string name)
    {
        string path = Path.Combine(_directory!, name);
        if (!File.Exists(path)) yield break;
        foreach (string line in File.ReadLines(path))
        {
            if (line.Length == 0) continue;
            T? value = default;
            try
            {
                value = JsonSerializer.Deserialize<T>(line, _json);
            }
            catch (JsonException)
            {
                // A line cut short by a crash; the rest of the cache is still good.
            }
            if (value is not null) yield return value;
        }
    }

    private void Append<T>(string name, T value)
    {
        if (_directory is null) return;
        Directory.CreateDirectory(_directory);
        File.AppendAllText(Path.Combine(_directory, name), JsonSerializer.Serialize(value, _json) + "\n", new System.Text.UTF8Encoding(false));
    }
}
