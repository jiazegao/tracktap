using TrackTap.Core.Library;
using TrackTap.Core.Locator;
using TrackTap.Core.Metadata;
using TrackTap.Core.Monitoring;
using TrackTap.Core.Recording;
using TrackTap.Core.Segmenting;
using TrackTap.Core.Storage;

namespace TrackTap.Core.Hosting;

public sealed class RecordingRunOptions
{
    /// <summary>The session's folder: it must not exist yet, or be empty.</summary>
    public required string SessionDirectory { get; init; }

    /// <summary>How songs are written. Its log is replaced by the session's songs.jsonl.</summary>
    public required ExportOptions Export { get; init; }

    /// <summary>The metadata lookup, or null for none. The run creates and disposes it.</summary>
    public ITunesLookupOptions? Lookup { get; init; }

    /// <summary>Keep the session's WAV chunks after the songs are saved.</summary>
    public bool KeepRawAudio { get; init; } = true;

    /// <summary>The executable to record, with or without ".exe".</summary>
    public required string TargetProcessName { get; init; }

    /// <summary>The app's name for people; untitled recordings are named after it.</summary>
    public string? TargetDisplayName { get; init; }

    /// <summary>Where track names come from; see <see cref="RecorderOptions.TrackNames"/>.</summary>
    public string TrackNames { get; init; } = MediaSessionMatcher.Auto;

    public TimeSpan ChunkLength { get; init; } = TimeSpan.FromMinutes(10);

    /// <summary>Stop by itself before the recordings or library drive fills up (<see cref="DiskSpace.WhileRecording"/>).</summary>
    public bool CheckDiskSpace { get; init; } = true;
}

/// <summary>What a recording produced.</summary>
/// <param name="RawAudioBytes">The size of the session's WAV chunks (deleted or kept).</param>
public sealed record RunSummary(SessionManifest Manifest, IReadOnlyList<ExportResult> Songs, bool RawAudioDeleted, long RawAudioBytes)
{
    public int Written => Songs.Count(s => s.Outcome == ExportOutcome.Written);
    public int Discarded => Songs.Count(s => s.Outcome == ExportOutcome.Discarded);
    public int Failed => Songs.Count(s => s.Outcome == ExportOutcome.Failed);
    public int Complete => Songs.Count(s => s.Outcome == ExportOutcome.Written && s.Segment.Status != SegmentStatus.Incomplete);
}

/// <summary>
/// One recording, from Start to Stop (docs/architecture.md, "Components"): the recorder (capture, track monitor and
/// segmenter) plus the exporter that writes each finished song as a tagged MP3. Used by the app and by the console's
/// record command.
/// </summary>
/// <remarks>
/// <see cref="Start"/> may be called from any thread. <see cref="Stop"/> blocks until every song is written, so call it
/// off the UI thread. <see cref="SongFinished"/> is raised on the recorder thread and <see cref="SongSaved"/> on the
/// exporter's; handlers must return quickly.
/// </remarks>
public sealed class RecordingRun : IDisposable
{
    private readonly RecordingRunOptions _options;
    private readonly ITunesLookup? _lookup;
    private int _songsFinished;
    private RunSummary? _summary;

    public RecordingRun(RecordingRunOptions options)
    {
        _options = options;
        Recorder = new Recorder(new RecorderOptions
        {
            Directory = options.SessionDirectory,
            TargetProcessName = options.TargetProcessName,
            TargetDisplayName = options.TargetDisplayName,
            TrackNames = options.TrackNames,
            ChunkLength = options.ChunkLength,
            SpaceCheck = options.CheckDiskSpace
                ? () => DiskSpace.WhileRecording(options.SessionDirectory, options.Export.LibraryDirectory)
                : null,
        });
        _lookup = options.Lookup is { } lookupOptions ? new ITunesLookup(lookupOptions) : null;
        var export = options.Export with
        {
            LogPath = Path.Combine(Recorder.Directory, SongRecord.FileName),
            Lookup = _lookup,
            TimeOf = hns => Recorder.Capture.TimeOf(hns),
        };
        Exporter = new SongExporter(export, () => new SessionAudioSource(Recorder.Directory));
        Exporter.Exported += (_, r) => SongSaved?.Invoke(this, r);
        Recorder.SegmentFinished += OnSegmentFinished;
    }

    public Recorder Recorder { get; }

    public RecordingSession Capture => Recorder.Capture;

    public SongExporter Exporter { get; }

    public string SessionDirectory => Recorder.Directory;

    public string LibraryDirectory => _options.Export.LibraryDirectory;

    public DateTimeOffset? StartedUtc { get; private set; }

    /// <summary>Songs the segmenter has finished; each is then queued for writing.</summary>
    public int SongsFinished => Volatile.Read(ref _songsFinished);

    /// <summary>A song was cut, before it is queued for writing. Raised on the recorder thread.</summary>
    public event EventHandler<Segment>? SongFinished;

    /// <summary>A song was written, discarded or failed. Raised on the exporter's thread.</summary>
    public event EventHandler<ExportResult>? SongSaved;

    public void Start()
    {
        StartedUtc = DateTimeOffset.UtcNow;
        Recorder.Start();
    }

    /// <summary>
    /// Stops the capture, cuts the last song, waits until every song is written and, unless the raw audio is to be
    /// kept, deletes the session's WAV chunks. Blocks; safe to call more than once.
    /// </summary>
    public RunSummary Stop()
    {
        if (_summary is not null) return _summary;
        var manifest = Recorder.Stop();
        var songs = Exporter.Complete();
        long bytes = RawAudio.Size(SessionDirectory);
        bool deleted = RawAudio.ShouldDelete(_options.KeepRawAudio, manifest, songs) && RawAudio.Delete(SessionDirectory);
        _summary = new RunSummary(manifest, songs, deleted, bytes);
        return _summary;
    }

    private void OnSegmentFinished(object? sender, Segment segment)
    {
        Interlocked.Increment(ref _songsFinished);
        try
        {
            SongFinished?.Invoke(this, segment);
        }
        catch (Exception)
        {
            // A display handler failed; the song is still written.
        }
        var cover = segment.Track is { } track ? Recorder.CoverFor(track)?.Bytes : null;
        Exporter.Enqueue(segment, cover);
    }

    public void Dispose()
    {
        Exporter.Dispose();
        Recorder.Dispose();
        _lookup?.Dispose();
    }
}

/// <summary>A session's raw audio: its WAV chunks and their packet indexes, about 10.6 MB per minute.</summary>
public static class RawAudio
{
    /// <summary>
    /// Whether a finished session's chunks can go: not if they are to be kept, a song failed (they are needed to
    /// make it again), or the capture reported errors (they show what happened).
    /// </summary>
    public static bool ShouldDelete(bool keep, SessionManifest manifest, IReadOnlyList<ExportResult> songs) =>
        !keep && manifest.Errors.Count == 0 && songs.All(s => s.Outcome != ExportOutcome.Failed);

    public static long Size(string sessionDirectory) =>
        Directory.Exists(sessionDirectory) ? Chunks(sessionDirectory).Sum(f => new FileInfo(f).Length) : 0;

    /// <summary>Deletes the chunks, keeping the small files (session.json, the logs, songs.jsonl and covers).</summary>
    /// <returns>True if every chunk is gone.</returns>
    public static bool Delete(string sessionDirectory)
    {
        bool all = true;
        foreach (string file in Chunks(sessionDirectory))
        {
            try
            {
                File.Delete(file);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                all = false;
            }
        }
        return all;
    }

    private static IEnumerable<string> Chunks(string sessionDirectory) =>
        Directory.EnumerateFiles(sessionDirectory, "chunk-*.wav").Concat(Directory.EnumerateFiles(sessionDirectory, "chunk-*.idx"));
}
