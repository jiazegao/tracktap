using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text;
using TrackTap.Core.Locator;
using TrackTap.Core.Monitoring;
using TrackTap.Core.Segmenting;
using TrackTap.Core.Storage;

namespace TrackTap.Core.Recording;

public sealed class RecorderOptions
{
    /// <summary>The session folder; see <see cref="RecordingOptions.Directory"/>.</summary>
    public required string Directory { get; init; }

    /// <summary>The executable to record, with or without ".exe"; see <see cref="RecordingOptions.TargetProcessName"/>.</summary>
    public required string TargetProcessName { get; init; }

    /// <summary>The app's name for people, kept in session.json.</summary>
    public string? TargetDisplayName { get; init; }

    public Func<int, bool>? CandidateFilter { get; init; }
    public TimeSpan ChunkLength { get; init; } = TimeSpan.FromMinutes(10);

    /// <summary>
    /// Where track names come from: <see cref="MediaSessionMatcher.Auto"/> (the recorded app's own media session),
    /// <see cref="MediaSessionMatcher.None"/>, or one media session's app ID.
    /// </summary>
    public string TrackNames { get; init; } = MediaSessionMatcher.Auto;

    /// <summary>See <see cref="RecordingOptions.SpaceCheck"/>.</summary>
    public Func<string?>? SpaceCheck { get; init; }

    public SegmenterOptions Segmenter { get; init; } = new();
}

/// <summary>
/// Records an app and cuts its sound into songs (docs/architecture.md, "Components"): the capture engine, the track
/// monitor (Windows' media controls), and the interpreter and segmenter on one recorder thread. Every monitor event
/// is kept in monitor.jsonl and every cover in covers/ (<see cref="SessionCovers"/>), so a session can be re-cut and
/// its MP3s made again offline.
/// </summary>
/// <remarks>
/// <see cref="SegmentFinished"/> and <see cref="Note"/> are raised on the recorder thread; handlers may take time
/// (writing a file is fine) but delay later songs while they run.
/// </remarks>
public sealed class Recorder : IDisposable
{
    public const string MonitorLogFile = "monitor.jsonl";

    /// <summary>SMTC delivers properties asynchronously, a few ms out of order; events are held this long and sorted.</summary>
    private const long ReorderHns = 5_000_000;

    private enum InputKind { Packet, Loss, Monitor, Note, Cover }

    private readonly record struct Input(InputKind Kind, PacketRecord Packet, long Frame, object? Payload);

    private readonly RecorderOptions _options;
    private readonly BlockingCollection<Input> _inputs = new(new ConcurrentQueue<Input>());
    private readonly List<MonitorEvent> _reorder = [];
    private readonly TrackInterpreter _interpreter = new();
    private Thread? _thread;
    private SmtcSource? _smtc;
    private volatile string? _targetPackageFamily;
    private Segmenter? _segmenter;
    private SessionAudioSource? _audio;
    private SessionCovers? _covers;
    private StreamWriter? _monitorLog;
    private volatile TrackInfo? _nowPlaying;
    private SessionManifest? _manifest;
    private bool _started;

    public Recorder(RecorderOptions options)
    {
        _options = options;
        Capture = new RecordingSession(new RecordingOptions
        {
            Directory = options.Directory,
            TargetProcessName = options.TargetProcessName,
            TargetDisplayName = options.TargetDisplayName,
            CandidateFilter = options.CandidateFilter,
            ChunkLength = options.ChunkLength,
            SpaceCheck = options.SpaceCheck,
        });
        Capture.PacketWritten += (_, packet) => Add(new Input(InputKind.Packet, packet, 0, null));
        Capture.AudioLost += (_, jump) => Add(new Input(InputKind.Loss, default, jump.SessionFrame, null));
        Capture.TargetChanged += (_, target) => OnTargetChanged(target);
    }

    /// <summary>The capture engine underneath: state, target, levels and statistics.</summary>
    public RecordingSession Capture { get; }

    public string Directory => Capture.Directory;

    /// <summary>What the app says is loaded, as of the last interpreted event (about half a second behind).</summary>
    public TrackInfo? NowPlaying => _nowPlaying;

    /// <summary>The app ID of the media session the track names come from, or null while there is none.</summary>
    public string? TrackNamesAppId => _smtc?.CurrentAppId;

    /// <summary>A finished song. Raised on the recorder thread, about 2 s after the song ends.</summary>
    public event EventHandler<Segment>? SegmentFinished;

    /// <summary>Something worth logging: a dropped segment, or a problem with the media controls.</summary>
    public event EventHandler<string>? Note;

    /// <summary>Every monitor event as it arrives, on the source's thread (for diagnostics).</summary>
    public event EventHandler<MonitorEvent>? Observed;

    /// <summary>The cover thumbnail SMTC gave for a track, if any.</summary>
    public SmtcSource.Cover? CoverFor(TrackInfo track) => _smtc?.CoverFor(track.Key);

    /// <summary>Audio of this session by session frame, for writing finished songs out.</summary>
    public IAudioSource Audio => _audio ?? throw new InvalidOperationException("The recorder hasn't started.");

    public void Start()
    {
        if (_started) throw new InvalidOperationException("A recorder can only be started once.");
        _started = true;
        Capture.Start();
        _audio = new SessionAudioSource(Capture.Directory);
        _covers = new SessionCovers(Capture.Directory);
        _segmenter = new Segmenter(_audio, _options.Segmenter);
        _monitorLog = new StreamWriter(Path.Combine(Capture.Directory, MonitorLogFile), append: false, new UTF8Encoding(false)) { NewLine = "\n" };
        _thread = new Thread(Run) { IsBackground = true, Name = "recorder" };
        _thread.Start();

        if (!MediaSessionMatcher.None.Equals(_options.TrackNames?.Trim(), StringComparison.OrdinalIgnoreCase))
        {
            _smtc = new SmtcSource(OnObserved,
                sessions => MediaSessionMatcher.Choose(sessions, _options.TrackNames, _options.TargetProcessName, _targetPackageFamily),
                (key, cover) => Add(new Input(InputKind.Cover, default, 0, (QpcClock.NowHns(), key, cover))));
            var smtc = _smtc;
            _ = Task.Run(async () =>
            {
                try
                {
                    await smtc.StartAsync();
                }
                catch (Exception ex)
                {
                    Add(new Input(InputKind.Note, default, 0, $"Windows' media controls are unavailable, so no track is named: {ex.Message}"));
                }
            });
        }
    }

    /// <summary>
    /// The recorded process is known, or has changed: a packaged app's media session is matched by its package, which
    /// only the running process tells. Runs on the controller's timer thread.
    /// </summary>
    private void OnTargetChanged(TargetInfo? target)
    {
        if (target is null) return;
        string? family = ProcessFacts.PackageFamilyName(target.ProcessId);
        if (family == _targetPackageFamily) return;
        _targetPackageFamily = family;
        _smtc?.Refresh();
    }

    /// <summary>Stops the monitor and the capture, cuts the last song and returns the session's manifest.</summary>
    public SessionManifest Stop()
    {
        if (!_started) throw new InvalidOperationException("The recorder hasn't started.");
        if (_manifest is not null) return _manifest;
        _smtc?.Dispose();
        _manifest = Capture.Stop(); // every packet has reached the queue once this returns
        _inputs.CompleteAdding();
        _thread?.Join();
        _audio?.Dispose();
        return _manifest;
    }

    public void Dispose()
    {
        if (_started && _manifest is null) Stop();
        Capture.Dispose();
        _inputs.Dispose();
    }

    private void OnObserved(MonitorEvent e)
    {
        Observed?.Invoke(this, e);
        Add(new Input(InputKind.Monitor, default, 0, e));
    }

    private void Add(Input input)
    {
        try
        {
            _inputs.TryAdd(input);
        }
        catch (Exception ex) when (ex is InvalidOperationException or ObjectDisposedException)
        {
            // Stopped: a late event from a source being shut down.
        }
    }

    private void Run()
    {
        var sincePump = Stopwatch.StartNew();
        while (true)
        {
            if (_inputs.TryTake(out var input, 100)) Handle(input);
            else if (_inputs.IsCompleted) break;
            if (sincePump.ElapsedMilliseconds >= 100)
            {
                Pump(QpcClock.NowHns() - ReorderHns);
                sincePump.Restart();
            }
        }
        Pump(long.MaxValue);
        _segmenter!.Finish();
        Publish();
        _monitorLog!.Dispose();
    }

    private void Handle(Input input)
    {
        switch (input.Kind)
        {
            case InputKind.Packet:
                _segmenter!.AddPacket(input.Packet);
                break;
            case InputKind.Loss:
                _segmenter!.AddLoss(input.Frame);
                break;
            case InputKind.Monitor:
                var e = (MonitorEvent)input.Payload!;
                _monitorLog!.WriteLine(e.ToJson());
                int i = _reorder.Count;
                while (i > 0 && _reorder[i - 1].Hns > e.Hns) i--;
                _reorder.Insert(i, e);
                break;
            case InputKind.Note:
                RaiseNote((string)input.Payload!);
                break;
            case InputKind.Cover:
                var (hns, key, cover) = ((long, string, SmtcSource.Cover))input.Payload!;
                try
                {
                    _covers!.Save(hns, key, cover.Bytes, cover.Width, cover.Height);
                }
                catch (IOException ex)
                {
                    RaiseNote($"couldn't keep a cover in the session: {ex.Message}");
                }
                break;
        }
    }

    /// <summary>Interprets the monitor events older than <paramref name="releaseBefore"/>, in time order, and lets the segmenter catch up.</summary>
    private void Pump(long releaseBefore)
    {
        int n = 0;
        while (n < _reorder.Count && _reorder[n].Hns <= releaseBefore) n++;
        for (int i = 0; i < n; i++) _interpreter.Add(_reorder[i]);
        _reorder.RemoveRange(0, n);
        _interpreter.Advance(releaseBefore);
        _segmenter!.AddRange(_interpreter.Take());
        var current = _interpreter.Current;
        _nowPlaying = current is { IsPlaceholder: false } ? current : null;
        _segmenter.Advance();
        Publish();
        _monitorLog!.Flush();
    }

    private void Publish()
    {
        foreach (string note in _segmenter!.TakeNotes()) RaiseNote(note);
        foreach (var segment in _segmenter.TakeFinished())
        {
            try
            {
                SegmentFinished?.Invoke(this, segment);
            }
            catch (Exception ex)
            {
                RaiseNote($"handling song #{segment.Number} failed: {ex.Message}");
            }
        }
    }

    private void RaiseNote(string note)
    {
        try
        {
            Note?.Invoke(this, note);
        }
        catch (Exception)
        {
            // A logging handler failed; nothing more to do.
        }
    }
}
