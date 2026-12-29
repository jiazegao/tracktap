using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text;
using System.Text.Json;
using TrackTap.Core.Metadata;
using TrackTap.Core.Mp3;
using TrackTap.Core.Segmenting;
using TrackTap.Core.Storage;
using TrackTap.Core.Tagging;

namespace TrackTap.Core.Library;

public enum IncompletePolicy
{
    /// <summary>Written to the incomplete template's folder (_Incomplete).</summary>
    Keep,

    /// <summary>Not written; only listed in songs.jsonl.</summary>
    Discard,
}

public sealed record ExportOptions
{
    /// <summary>The music library's root folder.</summary>
    public required string LibraryDirectory { get; init; }

    public Mp3Settings Encoder { get; init; } = Mp3Settings.Default;

    public string Template { get; init; } = PathTemplate.DefaultLibrary;

    public string IncompleteTemplate { get; init; } = PathTemplate.DefaultIncomplete;

    public IncompletePolicy Incomplete { get; init; } = IncompletePolicy.Keep;

    /// <summary>Incomplete songs shorter than this aren't kept (fragments from skipping through songs).</summary>
    public double MinimumIncompleteSeconds { get; init; }

    /// <summary>Keep recordings of sound that no track covered (<see cref="SegmentStatus.Untitled"/>).</summary>
    public bool KeepUntitled { get; init; } = true;

    /// <summary>What untitled recordings are named after: the recorded app's name.</summary>
    public string UntitledName { get; init; } = DefaultUntitledName;

    public const string DefaultUntitledName = "Recording";

    /// <summary>
    /// The wall-clock time of a QPC time (100 ns) in the session, for dating untitled recordings; null uses the
    /// time now.
    /// </summary>
    public Func<long, DateTimeOffset>? TimeOf { get; init; }

    /// <summary>songs.jsonl, which gets a line per song; null for none.</summary>
    public string? LogPath { get; init; }

    /// <summary>The metadata lookup, or null to leave the fields the player doesn't give empty.</summary>
    public ITrackLookup? Lookup { get; init; }

    /// <summary>How long to wait for a song's audio to reach the session's files before giving up on it.</summary>
    public TimeSpan AudioWait { get; init; } = TimeSpan.FromSeconds(10);
}

public enum ExportOutcome
{
    Written,
    Discarded,
    Failed,
}

/// <summary>What happened to one song.</summary>
/// <param name="Path">The MP3's full path, if written.</param>
/// <param name="RelativePath">The MP3's path inside the library.</param>
public sealed record ExportResult(
    Segment Segment,
    ExportOutcome Outcome,
    SongTags Tags,
    LookupOutcome Lookup,
    string? Path = null,
    string? RelativePath = null,
    Mp3EncodeResult? Mp3 = null,
    CoverImage? Cover = null,
    string? Detail = null);

/// <summary>
/// Turns finished songs into tagged MP3s in the library (docs/architecture.md, "Saving songs"): a background queue,
/// so encoding never holds up the recorder. For each song: the metadata lookup if set, the name, the cover, the
/// encode to a temporary file in the destination folder, the tags, then a rename to the first unused name. An
/// untitled recording is named after the app and the time of its first sound.
/// </summary>
/// <remarks>
/// <see cref="Exported"/> is raised on the worker thread. The worker reads the audio through its own source (from
/// the factory), never the recorder's.
/// </remarks>
public sealed class SongExporter : IDisposable
{
    private readonly ExportOptions _options;
    private readonly Func<IAudioSource> _openAudio;
    private readonly PathTemplate _template;
    private readonly PathTemplate _incompleteTemplate;
    private readonly BlockingCollection<(Segment Segment, byte[]? Cover)> _queue = new(new ConcurrentQueue<(Segment, byte[]?)>());
    private readonly List<ExportResult> _results = [];
    private readonly CancellationTokenSource _cancel = new();
    private readonly object _lock = new();

    /// <summary>
    /// Covers already prepared, by the original's content: an album's songs share one, so it is scaled once rather
    /// than once per song (each scaling allocates about 1.5 MB, which the garbage collector has to clean up while the
    /// capture runs).
    /// </summary>
    private readonly List<(byte[] Original, CoverImage? Prepared)> _preparedCovers = [];

    private Thread? _thread;

    public SongExporter(ExportOptions options, Func<IAudioSource> openAudio)
    {
        options.Encoder.Validate();
        _options = options;
        _openAudio = openAudio;
        _template = PathTemplate.Parse(options.Template);
        _incompleteTemplate = PathTemplate.Parse(options.IncompleteTemplate);
    }

    public ExportOptions Options => _options;

    /// <summary>A song was written, discarded or failed. Raised on the worker thread.</summary>
    public event EventHandler<ExportResult>? Exported;

    /// <summary>Songs still waiting or being written.</summary>
    public int Pending => _queue.Count + (_busy ? 1 : 0);

    private volatile bool _busy;

    /// <summary>Queues a finished song with SMTC's cover thumbnail, if any.</summary>
    public void Enqueue(Segment segment, byte[]? cover)
    {
        lock (_lock)
        {
            if (_thread is null)
            {
                _thread = new Thread(Run) { IsBackground = true, Name = "exporter", Priority = ThreadPriority.BelowNormal };
                _thread.Start();
            }
        }
        _queue.Add((segment, cover));
    }

    /// <summary>Waits until every queued song is written, then stops the worker. Returns every song's result.</summary>
    public IReadOnlyList<ExportResult> Complete()
    {
        _queue.CompleteAdding();
        _thread?.Join();
        lock (_results) return [.. _results];
    }

    public void Dispose()
    {
        _cancel.Cancel();
        if (!_queue.IsAddingCompleted) _queue.CompleteAdding();
        _thread?.Join();
        _queue.Dispose();
        _cancel.Dispose();
    }

    private void Run()
    {
        IAudioSource? audio = null;
        try
        {
            foreach (var (segment, cover) in _queue.GetConsumingEnumerable())
            {
                _busy = true;
                ExportResult result;
                try
                {
                    audio ??= _openAudio();
                    result = Export(segment, cover, audio, _cancel.Token);
                }
                catch (Exception ex)
                {
                    result = new ExportResult(segment, ExportOutcome.Failed, SongTags.From(segment.Track), LookupOutcome.Off, Detail: ex.Message);
                }
                lock (_results) _results.Add(result);
                Log(result);
                try
                {
                    Exported?.Invoke(this, result);
                }
                catch (Exception)
                {
                    // A handler failed; the song is written and logged regardless.
                }
                _busy = false;
            }
        }
        finally
        {
            (audio as IDisposable)?.Dispose();
        }
    }

    /// <summary>Writes one song now, on the calling thread; <see cref="Enqueue"/> does this on the worker.</summary>
    public ExportResult Export(Segment segment, byte[]? cover, IAudioSource audio, CancellationToken cancel = default)
    {
        var tags = SongTags.From(segment.Track);
        bool untitled = segment.Status == SegmentStatus.Untitled;
        bool incomplete = segment.Status == SegmentStatus.Incomplete;
        IReadOnlyList<string>? untitledNames = null;
        if (untitled)
        {
            untitledNames = UntitledNames(segment);
            tags = new SongTags { Title = untitledNames[^1] };
            if (!_options.KeepUntitled)
                return new ExportResult(segment, ExportOutcome.Discarded, tags, LookupOutcome.Off, Detail: "recordings without track names aren't kept");
        }
        if (incomplete && _options.Incomplete == IncompletePolicy.Discard)
            return new ExportResult(segment, ExportOutcome.Discarded, tags, LookupOutcome.Off, Detail: "incomplete songs are discarded");
        if (incomplete && segment.Seconds < _options.MinimumIncompleteSeconds)
            return new ExportResult(segment, ExportOutcome.Discarded, tags, LookupOutcome.Off,
                Detail: $"incomplete and shorter than {_options.MinimumIncompleteSeconds:0.#} s");

        var lookup = LookupOutcome.Off;
        if (_options.Lookup is { } lookupService && segment.Track is { IsPlaceholder: false } track)
        {
            lookup = lookupService.Find(track, segment.DurationSeconds, cancel);
            if (lookup.Metadata is { } metadata) tags = metadata.Complete(tags, track);
        }

        var names = untitledNames ?? (incomplete ? _incompleteTemplate.NamesFor(tags, incomplete: true) : _template.NamesFor(tags));
        names = FileNames.Fit(_options.LibraryDirectory, names, ".mp3");
        string target = System.IO.Path.Combine([System.IO.Path.GetFullPath(_options.LibraryDirectory), .. names]) + ".mp3";
        string folder = System.IO.Path.GetDirectoryName(target)!;
        var image = PrepareCover(cover);
        WaitForAudio(audio, segment.LastFrame, cancel);
        Directory.CreateDirectory(folder);

        string temp = System.IO.Path.Combine(folder, $"~ttap{Guid.NewGuid().ToString("N")[..8]}.tmp");
        try
        {
            Mp3EncodeResult mp3;
            using (var file = new FileStream(temp, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None))
                mp3 = Mp3Encoder.Encode(audio, segment.Parts, file, _options.Encoder, cancel);
            Mp3Tagger.Write(temp, tags, image);
            string final = MoveToUnusedName(temp, target);
            return new ExportResult(segment, ExportOutcome.Written, tags, lookup, final,
                System.IO.Path.GetRelativePath(_options.LibraryDirectory, final), mp3, image);
        }
        finally
        {
            if (File.Exists(temp)) File.Delete(temp);
        }
    }

    /// <summary>
    /// Where an untitled recording goes: "App 2026-12-13 20.15.02", the local time of its first sound, in a folder
    /// named after the app when songs go in folders too, else in the library folder itself.
    /// </summary>
    private IReadOnlyList<string> UntitledNames(Segment segment)
    {
        string app = FileNames.CleanComponent(string.IsNullOrWhiteSpace(_options.UntitledName) ? ExportOptions.DefaultUntitledName : _options.UntitledName, 60);
        var time = (_options.TimeOf?.Invoke(segment.StartHns) ?? DateTimeOffset.Now).ToLocalTime();
        string name = $"{app} {time.ToString("yyyy-MM-dd HH.mm.ss", System.Globalization.CultureInfo.InvariantCulture)}";
        return _options.Template.Contains('\\') ? [app, name] : [name];
    }

    private CoverImage? PrepareCover(byte[]? cover)
    {
        if (cover is null) return null;
        lock (_preparedCovers)
        {
            foreach (var (original, prepared) in _preparedCovers)
                if (ReferenceEquals(original, cover) || original.AsSpan().SequenceEqual(cover)) return prepared;
        }
        var image = CoverArt.Prepare(cover);
        lock (_preparedCovers)
        {
            _preparedCovers.Add((cover, image));
            if (_preparedCovers.Count > 8) _preparedCovers.RemoveAt(0);
        }
        return image;
    }

    private void WaitForAudio(IAudioSource audio, long endFrame, CancellationToken cancel)
    {
        var waited = Stopwatch.StartNew();
        while (audio.EndFrame < endFrame)
        {
            if (waited.Elapsed > _options.AudioWait)
                throw new EndOfStreamException($"Only {audio.EndFrame} of the song's {endFrame} frames reached the session's files.");
            cancel.ThrowIfCancellationRequested();
            Thread.Sleep(50);
        }
    }

    private static string MoveToUnusedName(string temp, string target)
    {
        for (int attempt = 0; attempt < 100; attempt++)
        {
            string candidate = FileNames.Unused(target);
            try
            {
                File.Move(temp, candidate, overwrite: false);
                return candidate;
            }
            catch (IOException) when (File.Exists(candidate))
            {
                // Taken since it was checked; try the next number.
            }
        }
        throw new IOException($"No free name for {target}.");
    }

    private void Log(ExportResult result)
    {
        if (_options.LogPath is not { } path) return;
        try
        {
            Directory.CreateDirectory(System.IO.Path.GetDirectoryName(System.IO.Path.GetFullPath(path))!);
            File.AppendAllText(path, SongRecord.From(result, _options).ToJson() + "\n", new UTF8Encoding(false));
        }
        catch (IOException)
        {
            // The log is a record, not the song; the MP3 is already written.
        }
    }
}

/// <summary>One line of songs.jsonl: a song, where its MP3 went and what it holds.</summary>
public sealed class SongRecord
{
    public const string FileName = "songs.jsonl";

    public int Number { get; set; }

    /// <summary>"written", "discarded" or "failed".</summary>
    public string Outcome { get; set; } = "";

    public string? Detail { get; set; }
    public string Status { get; set; } = "";
    public List<string> Issues { get; set; } = [];
    public double Seconds { get; set; }
    public double? DurationSeconds { get; set; }
    public List<long[]> Parts { get; set; } = [];
    public string? ArtistLine { get; set; }
    public SongTags Tags { get; set; } = new();
    public string Lookup { get; set; } = "";
    public long? CatalogueTrackId { get; set; }
    public long? CatalogueAlbumId { get; set; }
    public string? Library { get; set; }

    /// <summary>The MP3's path inside the library.</summary>
    public string? File { get; set; }

    public long? Bytes { get; set; }
    public string? Encoder { get; set; }

    /// <summary>How much quieter than the recording the MP3 was made, in dB. Logs from before that was a setting don't have it.</summary>
    public int? QuieterDb { get; set; }

    public double? Kbps { get; set; }
    public int? MpegFrames { get; set; }
    public int? EncoderDelay { get; set; }
    public int? Padding { get; set; }
    public string? Cover { get; set; }
    public DateTimeOffset Utc { get; set; }

    public static SongRecord From(ExportResult r, ExportOptions options)
    {
        var segment = SegmentRecord.From(r.Segment);
        return new SongRecord
        {
            Number = segment.Number,
            Outcome = r.Outcome.ToString().ToLowerInvariant(),
            Detail = r.Detail,
            Status = segment.Status,
            Issues = segment.Issues,
            Seconds = segment.Seconds,
            DurationSeconds = segment.DurationSeconds,
            Parts = segment.Parts,
            ArtistLine = segment.ArtistLine,
            Tags = r.Tags,
            Lookup = r.Lookup.ToString(),
            CatalogueTrackId = r.Lookup.Metadata?.TrackId,
            CatalogueAlbumId = r.Lookup.Metadata?.CollectionId,
            Library = r.Path is null ? null : System.IO.Path.GetFullPath(options.LibraryDirectory),
            File = r.RelativePath,
            Bytes = r.Mp3 is null || r.Path is null ? null : new FileInfo(r.Path).Length,
            Encoder = r.Mp3 is null ? null : $"LAME {Mp3Encoder.LameVersion}, {options.Encoder}",
            QuieterDb = r.Mp3 is null ? null : options.Encoder.QuieterDb,
            Kbps = r.Mp3 is null ? null : Math.Round(r.Mp3.Kbps, 1),
            MpegFrames = r.Mp3?.MpegFrames,
            EncoderDelay = r.Mp3?.EncoderDelay,
            Padding = r.Mp3?.Padding,
            Cover = r.Cover?.ToString(),
            Utc = DateTimeOffset.UtcNow,
        };
    }

    private static readonly JsonSerializerOptions LineOptions = new(SessionManifest.JsonOptions) { WriteIndented = false };

    public string ToJson() => JsonSerializer.Serialize(this, LineOptions);

    public static List<SongRecord> ReadAll(string path) =>
        System.IO.File.ReadLines(path).Where(l => l.Length > 0)
            .Select(l => JsonSerializer.Deserialize<SongRecord>(l, SessionManifest.JsonOptions)!)
            .ToList();
}
