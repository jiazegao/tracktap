using Windows.Media.Control;
using Windows.Storage.Streams;

namespace TrackTap.Core.Monitoring;

/// <summary>
/// Reads one app's session in Windows' media controls (SMTC): the source of track events. Which session is the
/// recorded app's is the chooser's call (<see cref="MediaSessionMatcher"/>). Every event is stamped with QPC time
/// on arrival. Read-only: nothing here controls playback.
/// </summary>
public sealed class SmtcSource : IDisposable
{
    private const int MaxThumbnails = 32;

    private readonly Action<MonitorEvent> _emit;
    private readonly Action<string, Cover>? _onCover;
    private readonly Func<IReadOnlyList<MediaSessionInfo>, MediaSessionInfo?> _choose;
    private readonly object _lock = new();
    private readonly Dictionary<string, Cover> _covers = [];
    private GlobalSystemMediaTransportControlsSessionManager? _manager;
    private GlobalSystemMediaTransportControlsSession? _session;
    private volatile string? _currentAppId;
    private bool _disposed;

    /// <summary>A cover thumbnail and its size in pixels, if the format is known.</summary>
    public sealed record Cover(byte[] Bytes, int? Width, int? Height, DateTime FetchedUtc)
    {
        public string Size => Width is { } w && Height is { } h ? $"{w}x{h}" : "unknown";
    }

    /// <param name="choose">Picks the session to read from those there are now, or null for none. Called whenever
    /// the sessions change and on <see cref="Refresh"/>, on a thread-pool thread.</param>
    /// <param name="onCover">Called with each cover fetched and the track's key, on a thread-pool thread.</param>
    public SmtcSource(Action<MonitorEvent> emit, Func<IReadOnlyList<MediaSessionInfo>, MediaSessionInfo?> choose, Action<string, Cover>? onCover = null)
    {
        _emit = emit;
        _choose = choose;
        _onCover = onCover;
    }

    /// <summary>The app ID of the session being read, or null while there is none.</summary>
    public string? CurrentAppId => _currentAppId;

    public async Task StartAsync()
    {
        var manager = await GlobalSystemMediaTransportControlsSessionManager.RequestAsync();
        lock (_lock)
        {
            if (_disposed) return;
            _manager = manager;
            manager.SessionsChanged += OnSessionsChanged;
        }
        await AttachAsync(QpcClock.NowHns());
    }

    /// <summary>Chooses again: what the chooser goes by (the recorded process, say) has changed.</summary>
    public void Refresh() => _ = AttachAsync(QpcClock.NowHns());

    /// <summary>The latest cover thumbnail SMTC gave for a track, by <see cref="TrackInfo.Key"/>.</summary>
    public Cover? CoverFor(string trackKey)
    {
        lock (_lock) return _covers.TryGetValue(trackKey, out var cover) ? cover : null;
    }

    private void OnSessionsChanged(GlobalSystemMediaTransportControlsSessionManager sender, SessionsChangedEventArgs args)
    {
        long t = QpcClock.NowHns();
        _ = AttachAsync(t);
    }

    private async Task AttachAsync(long t)
    {
        GlobalSystemMediaTransportControlsSession? match;
        lock (_lock)
        {
            if (_disposed || _manager is null) return;
            var sessions = _manager.GetSessions();
            var chosen = _choose(sessions.Select(s => new MediaSessionInfo(s.SourceAppUserModelId, IsPlaying(s))).ToList());
            match = chosen is null ? null : sessions.FirstOrDefault(s => s.SourceAppUserModelId == chosen.AppId);
            if (match is null)
            {
                if (_session is not null)
                {
                    Detach(_session);
                    _session = null;
                    _currentAppId = null;
                    _emit(new MonitorEvent(t, MonitorEventKind.SmtcSession) { SessionPresent = false });
                }
                return;
            }
            if (_session is not null && _session.SourceAppUserModelId == match.SourceAppUserModelId) return;
            if (_session is not null) Detach(_session);
            _session = match;
            _currentAppId = match.SourceAppUserModelId;
            match.MediaPropertiesChanged += OnMedia;
            match.PlaybackInfoChanged += OnPlayback;
            match.TimelinePropertiesChanged += OnTimeline;
        }
        _emit(new MonitorEvent(t, MonitorEventKind.SmtcSession) { SessionPresent = true, Detail = match.SourceAppUserModelId });
        // The state first, then the track, so the track's first event already knows whether it plays and where.
        EmitPlayback(match, t, initial: true);
        EmitTimeline(match, t, initial: true);
        await EmitMediaAsync(match, t, initial: true);
    }

    private static bool IsPlaying(GlobalSystemMediaTransportControlsSession session)
    {
        try
        {
            return session.GetPlaybackInfo().PlaybackStatus == GlobalSystemMediaTransportControlsSessionPlaybackStatus.Playing;
        }
        catch (Exception)
        {
            return false; // the session went away
        }
    }

    private void Detach(GlobalSystemMediaTransportControlsSession session)
    {
        session.MediaPropertiesChanged -= OnMedia;
        session.PlaybackInfoChanged -= OnPlayback;
        session.TimelinePropertiesChanged -= OnTimeline;
    }

    private void OnMedia(GlobalSystemMediaTransportControlsSession session, MediaPropertiesChangedEventArgs args)
    {
        long t = QpcClock.NowHns();
        _ = EmitMediaAsync(session, t, initial: false);
    }

    private void OnPlayback(GlobalSystemMediaTransportControlsSession session, PlaybackInfoChangedEventArgs args) =>
        EmitPlayback(session, QpcClock.NowHns(), initial: false);

    private void OnTimeline(GlobalSystemMediaTransportControlsSession session, TimelinePropertiesChangedEventArgs args) =>
        EmitTimeline(session, QpcClock.NowHns(), initial: false);

    private async Task EmitMediaAsync(GlobalSystemMediaTransportControlsSession session, long t, bool initial)
    {
        try
        {
            var p = await session.TryGetMediaPropertiesAsync();
            if (p is null) return;
            _emit(new MonitorEvent(t, MonitorEventKind.SmtcMedia)
            {
                IsInitial = initial,
                Title = p.Title,
                Artist = p.Artist,
                AlbumTitle = p.AlbumTitle,
                AlbumArtist = p.AlbumArtist,
            });
            if (p.Thumbnail is { } thumbnail)
                _ = FetchCoverAsync(TrackInfo.From(p.Title, p.Artist, p.AlbumTitle).Key, thumbnail);
        }
        catch (Exception ex)
        {
            _emit(new MonitorEvent(t, MonitorEventKind.SmtcMedia) { IsInitial = initial, Detail = $"error: {ex.Message}" });
        }
    }

    private void EmitPlayback(GlobalSystemMediaTransportControlsSession session, long t, bool initial)
    {
        try
        {
            var info = session.GetPlaybackInfo();
            _emit(new MonitorEvent(t, MonitorEventKind.SmtcPlayback) { IsInitial = initial, State = Map(info.PlaybackStatus) });
        }
        catch (Exception ex)
        {
            _emit(new MonitorEvent(t, MonitorEventKind.SmtcPlayback) { IsInitial = initial, Detail = $"error: {ex.Message}" });
        }
    }

    private void EmitTimeline(GlobalSystemMediaTransportControlsSession session, long t, bool initial)
    {
        try
        {
            var timeline = session.GetTimelineProperties();
            var status = session.GetPlaybackInfo().PlaybackStatus;
            bool playing = status == GlobalSystemMediaTransportControlsSessionPlaybackStatus.Playing;
            // Position is as of LastUpdatedTime; while playing, it has moved on since.
            double age = (DateTimeOffset.Now - timeline.LastUpdatedTime).TotalSeconds;
            _emit(new MonitorEvent(t, MonitorEventKind.SmtcTimeline)
            {
                IsInitial = initial,
                Position = timeline.Position.TotalSeconds + (playing ? Math.Max(0, age) : 0),
                Duration = (timeline.EndTime - timeline.StartTime).TotalSeconds,
                State = Map(status),
            });
        }
        catch (Exception ex)
        {
            _emit(new MonitorEvent(t, MonitorEventKind.SmtcTimeline) { IsInitial = initial, Detail = $"error: {ex.Message}" });
        }
    }

    private async Task FetchCoverAsync(string key, IRandomAccessStreamReference reference)
    {
        try
        {
            using var stream = await reference.OpenReadAsync();
            if (stream.Size is 0 or > 16 * 1024 * 1024) return;
            using var reader = new DataReader(stream);
            await reader.LoadAsync((uint)stream.Size);
            var bytes = new byte[stream.Size];
            reader.ReadBytes(bytes);
            var (width, height) = ImageSize(bytes);
            var cover = new Cover(bytes, width, height, DateTime.UtcNow);
            lock (_lock)
            {
                if (_disposed) return;
                _covers[key] = cover;
                if (_covers.Count > MaxThumbnails)
                {
                    foreach (var old in _covers.OrderBy(c => c.Value.FetchedUtc).Take(_covers.Count - MaxThumbnails).ToList())
                        _covers.Remove(old.Key);
                }
            }
            _onCover?.Invoke(key, cover);
        }
        catch (Exception)
        {
            // No cover for this track; the song is written without one.
        }
    }

    /// <summary>Width and height of a PNG or JPEG, from its header.</summary>
    public static (int? Width, int? Height) ImageSize(byte[] image)
    {
        if (image.Length >= 24 && image[0] == 0x89 && image[1] == 0x50 && image[2] == 0x4E && image[3] == 0x47)
            return (ReadBigEndian(image, 16), ReadBigEndian(image, 20));
        if (image.Length >= 4 && image[0] == 0xFF && image[1] == 0xD8)
        {
            int i = 2;
            while (i + 9 < image.Length && image[i] == 0xFF)
            {
                byte marker = image[i + 1];
                int length = (image[i + 2] << 8) | image[i + 3];
                // Start-of-frame markers (C0–CF except C4, C8 and CC) hold the dimensions.
                if (marker is >= 0xC0 and <= 0xCF and not 0xC4 and not 0xC8 and not 0xCC)
                    return ((image[i + 7] << 8) | image[i + 8], (image[i + 5] << 8) | image[i + 6]);
                i += 2 + length;
            }
        }
        return (null, null);
    }

    private static int ReadBigEndian(byte[] b, int at) => (b[at] << 24) | (b[at + 1] << 16) | (b[at + 2] << 8) | b[at + 3];

    private static PlaybackState Map(GlobalSystemMediaTransportControlsSessionPlaybackStatus status) => status switch
    {
        GlobalSystemMediaTransportControlsSessionPlaybackStatus.Closed => PlaybackState.Closed,
        GlobalSystemMediaTransportControlsSessionPlaybackStatus.Opened => PlaybackState.Opened,
        GlobalSystemMediaTransportControlsSessionPlaybackStatus.Changing => PlaybackState.Changing,
        GlobalSystemMediaTransportControlsSessionPlaybackStatus.Stopped => PlaybackState.Stopped,
        GlobalSystemMediaTransportControlsSessionPlaybackStatus.Playing => PlaybackState.Playing,
        GlobalSystemMediaTransportControlsSessionPlaybackStatus.Paused => PlaybackState.Paused,
        _ => PlaybackState.Unknown,
    };

    public void Dispose()
    {
        lock (_lock)
        {
            _disposed = true;
            if (_session is not null) Detach(_session);
            _session = null;
            _currentAppId = null;
            if (_manager is not null) _manager.SessionsChanged -= OnSessionsChanged;
            _manager = null;
        }
    }
}
