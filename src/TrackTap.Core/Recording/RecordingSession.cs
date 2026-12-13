using System.Runtime;
using System.Text.Json.Nodes;
using TrackTap.Core.Capture;
using TrackTap.Core.Locator;
using TrackTap.Core.Storage;

namespace TrackTap.Core.Recording;

public enum RecorderState
{
    NotStarted,

    /// <summary>No process with the target's name is running.</summary>
    WaitingForTarget,

    Capturing,

    /// <summary>The target runs but its capture couldn't start; the controller keeps trying.</summary>
    Retrying,

    /// <summary>Writing failed (for example, the disk is full); capture has stopped.</summary>
    Faulted,

    Stopped,
}

public sealed record RecorderStatus(RecorderState State, string? Detail);

public enum RecorderWarningKind
{
    /// <summary>
    /// Capture is silent while the target's session shows signal. The cause may be content protection, so the
    /// ground rules say to stop and tell the user, and not to look for a workaround.
    /// </summary>
    SilentWhilePlaying,

    /// <summary>The target's session is muted or at zero volume in the Windows mixer, which silences the capture.</summary>
    MutedInMixer,

    /// <summary>The target's session volume in the Windows mixer is below 100%, which lowers the recording's level.</summary>
    MixerVolumeBelowFull,

    /// <summary>Finding the target failed; the next tick tries again.</summary>
    ScanFailed,
}

public sealed record RecorderWarning(RecorderWarningKind Kind, string Message);

public sealed class RecordingOptions
{
    /// <summary>The session's folder. It is created if needed and must not already hold a session.</summary>
    public required string Directory { get; init; }

    /// <summary>
    /// The executable to capture, with or without ".exe": the one that owns the app's audio session, which for some
    /// apps is a helper process and not the one that shows the window.
    /// </summary>
    public required string TargetProcessName { get; init; }

    /// <summary>The app's name for people, kept in session.json so recordings without track names can be named after it.</summary>
    public string? TargetDisplayName { get; init; }

    /// <summary>If set, only processes whose PID it accepts can become the target. For tests and tools.</summary>
    public Func<int, bool>? CandidateFilter { get; init; }

    /// <summary>How often the controller looks for the target, restarts failed streams and runs the watchdog.
    /// <see cref="Timeout.InfiniteTimeSpan"/> turns the timer off (tests call <see cref="RecordingSession.Tick"/>).</summary>
    public TimeSpan PollInterval { get; init; } = TimeSpan.FromSeconds(1);

    /// <summary>Audio per chunk file. Chunks roll only between packets.</summary>
    public TimeSpan ChunkLength { get; init; } = TimeSpan.FromMinutes(10);

    /// <summary>Switch the GC to SustainedLowLatency while recording, so collections don't stall the capture thread.</summary>
    public bool UseLowLatencyGc { get; init; } = true;

    /// <summary>Ticks of silence-while-playing before <see cref="RecorderWarningKind.SilentWhilePlaying"/>.</summary>
    public int WatchdogTicks { get; init; } = 5;

    /// <summary>
    /// A running stream that hands over no packet for this long has stalled, and is restarted (docs/architecture.md, "A
    /// stalled capture"). Process loopback delivers a packet every 10 ms even in silence, so only a stuck stream goes
    /// quiet. Zero turns the check off.
    /// </summary>
    public TimeSpan StallTimeout { get; init; } = TimeSpan.FromSeconds(3);

    /// <summary>
    /// Called every <see cref="SpaceCheckInterval"/> while recording: returns why recording must stop (the disk is
    /// nearly full), or null to carry on. A reason puts the session in <see cref="RecorderState.Faulted"/>.
    /// </summary>
    public Func<string?>? SpaceCheck { get; init; }

    public TimeSpan SpaceCheckInterval { get; init; } = TimeSpan.FromSeconds(10);
}

/// <summary>
/// One recording session: finds the target process, captures it with process loopback, and writes the audio,
/// packet index and events to a session folder, following the target through restarts and PID changes.
/// </summary>
/// <remarks>
/// <para>Threads: the capture thread only copies packets; the writer thread raises <see cref="LevelUpdated"/>,
/// <see cref="PacketWritten"/> and <see cref="AudioLost"/>; a timer thread runs the controller and raises the other
/// events. Handlers must return quickly. Don't call <see cref="Stop"/> from a writer-thread handler.</para>
/// </remarks>
public sealed class RecordingSession : IDisposable
{
    private readonly RecordingOptions _options;
    private readonly ITargetScanner _scanner;
    private readonly bool _ownsScanner;
    private readonly ICaptureStreamFactory _streamFactory;
    private readonly SilenceWatchdog _watchdog;
    private readonly object _gate = new();
    private readonly object _levelLock = new();
    private readonly List<string> _warnings = [];
    private readonly List<string> _errors = [];

    private SessionEventLog? _events;
    private CaptureWriter? _writer;
    private Timer? _timer;
    private ICaptureStream? _stream;
    private volatile TargetInfo? _target;
    private volatile RecorderState _state = RecorderState.NotStarted;
    private SessionManifest _manifest = new();
    private GCLatencyMode? _previousGcMode;
    private LevelReading _lastLevel;
    private int _nextStream;
    private int _startFailures;
    private long _nextAttemptHns;
    private bool _volumeChecked;
    private bool _scanWarned;

    // Stall detection (docs/architecture.md, "A stalled capture").
    private const long MaxStallLimitHns = 48 * QpcClock.UnitsPerSecond;
    private readonly long _stallTimeoutHns;
    private long _stallLimitHns;
    private long _lastReceived;
    private long _quietHns;
    private long _lastTickHns;
    private bool _stalling;
    private volatile string? _restartReason;
    private long _lastSpaceCheckHns;
    private bool _spaceCheckWarned;

    public RecordingSession(RecordingOptions options)
        : this(options, new SystemTargetScanner(options.TargetProcessName, options.CandidateFilter), new ProcessLoopbackStreamFactory(), ownsScanner: true)
    {
    }

    internal RecordingSession(RecordingOptions options, ITargetScanner scanner, ICaptureStreamFactory streamFactory, bool ownsScanner = false)
    {
        _options = options;
        _scanner = scanner;
        _ownsScanner = ownsScanner;
        _streamFactory = streamFactory;
        _watchdog = new SilenceWatchdog(options.WatchdogTicks);
        _stallTimeoutHns = Math.Max(0, options.StallTimeout.Ticks); // TimeSpan ticks are 100 ns, like hns
        _stallLimitHns = _stallTimeoutHns;
        Directory = Path.GetFullPath(options.Directory);
    }

    public string Directory { get; }

    public RecorderState State => _state;

    /// <summary>The process being captured or about to be, with its session's state at the last tick.</summary>
    public TargetInfo? Target => _target;

    /// <summary>The wall-clock time of a QPC time (100 ns) in this session.</summary>
    public DateTimeOffset TimeOf(long hns) => _manifest.TimeOf(hns);

    /// <summary>The latest level reading (20 per second while capturing).</summary>
    public LevelReading LastLevel
    {
        get { lock (_levelLock) return _lastLevel; }
    }

    /// <summary>Raised on the controller's thread when the state changes.</summary>
    public event EventHandler<RecorderStatus>? StateChanged;

    /// <summary>Raised on the controller's thread when a different process becomes the target, or none.</summary>
    public event EventHandler<TargetInfo?>? TargetChanged;

    /// <summary>Raised on the writer thread for every 50 ms of audio.</summary>
    public event EventHandler<LevelReading>? LevelUpdated;

    /// <summary>Raised on the writer thread for every packet, once it is on disk.</summary>
    public event EventHandler<PacketRecord>? PacketWritten;

    /// <summary>Raised on the writer thread when audible audio was lost (a timestamp jump with audio on both sides).</summary>
    public event EventHandler<TimestampJump>? AudioLost;

    /// <summary>Raised on the controller's thread.</summary>
    public event EventHandler<RecorderWarning>? Warning;

    public CaptureStats Stats => _writer?.Snapshot() ?? new CaptureStats(0, 0, 0, 0, 0, 0, 0, 0, 0, 0);

    public void Start()
    {
        lock (_gate)
        {
            if (_state != RecorderState.NotStarted) throw new InvalidOperationException("A recording session can only be started once.");
            System.IO.Directory.CreateDirectory(Directory);
            string manifestPath = Path.Combine(Directory, SessionManifest.FileName);
            if (File.Exists(manifestPath)) throw new InvalidOperationException($"{Directory} already holds a recording session.");

            long chunkFrames = Math.Max(CaptureFormat.SampleRate, CaptureFormat.SecondsToFrames(_options.ChunkLength.TotalSeconds));
            _manifest = new SessionManifest
            {
                TargetProcessName = SystemTargetScanner.NormalizeName(_options.TargetProcessName) + ".exe",
                TargetDisplayName = _options.TargetDisplayName,
                ChunkFrames = chunkFrames,
                StartedUtc = DateTimeOffset.UtcNow,
                StartedHns = QpcClock.NowHns(),
            };
            _manifest.Save(manifestPath);

            _events = new SessionEventLog(Path.Combine(Directory, SessionEventLog.FileName));
            _writer = new CaptureWriter(Directory, chunkFrames, _events);
            _writer.LevelUpdated += OnLevel;
            _writer.PacketWritten += record => PacketWritten?.Invoke(this, record);
            _writer.JumpDetected += jump =>
            {
                if (jump.Kind == JumpKind.AudibleLoss) AudioLost?.Invoke(this, jump);
            };
            _writer.Note("session-started", new JsonObject
            {
                ["target"] = _manifest.TargetProcessName,
                ["chunkFrames"] = chunkFrames,
                ["pollMs"] = _options.PollInterval.TotalMilliseconds,
            });

            if (_options.UseLowLatencyGc)
            {
                _previousGcMode = GCSettings.LatencyMode;
                GCSettings.LatencyMode = GCLatencyMode.SustainedLowLatency;
            }
            SetState(RecorderState.WaitingForTarget, $"looking for {_manifest.TargetProcessName}");

            // The first tick runs at once on a thread-pool (MTA) thread: Core Audio objects must not be created on
            // the caller's thread, which may be a UI (STA) thread.
            if (_options.PollInterval > TimeSpan.Zero && _options.PollInterval != Timeout.InfiniteTimeSpan)
                _timer = new Timer(_ => Tick(), null, TimeSpan.Zero, _options.PollInterval);
        }
    }

    /// <summary>
    /// Stops capturing, finishes the files and writes the final session.json. Safe to call more than once.
    /// </summary>
    public SessionManifest Stop()
    {
        lock (_gate)
        {
            if (_state == RecorderState.NotStarted) throw new InvalidOperationException("The session hasn't been started.");
            if (_state == RecorderState.Stopped) return _manifest;

            _timer?.Dispose();
            _timer = null;
            StopStream("recording stopped");
            var result = _writer!.Complete();
            long now = QpcClock.NowHns();

            _manifest.StoppedUtc = DateTimeOffset.UtcNow;
            _manifest.StoppedHns = now;
            _manifest.Frames = result.Frames;
            _manifest.Packets = result.Packets;
            _manifest.Streams = result.Streams;
            _manifest.Chunks = result.Chunks;
            _manifest.Totals = result.Totals;
            if (result.Failure is { } failure && !_errors.Contains(failure)) _errors.Add(failure);
            _manifest.Warnings = [.. _warnings];
            _manifest.Errors = [.. _errors];
            _manifest.Complete = result.Failure is null;

            try
            {
                _events!.Write("session-stopped", now, new JsonObject
                {
                    ["frames"] = result.Frames,
                    ["packets"] = result.Packets,
                    ["streams"] = result.Streams.Count,
                    ["chunks"] = result.Chunks.Count,
                    ["audibleLosses"] = result.Totals.AudibleLosses,
                    ["benignJumps"] = result.Totals.BenignJumps,
                });
            }
            catch (Exception)
            {
                // The manifest below still records the totals.
            }
            _events!.Dispose();
            _manifest.Save(Path.Combine(Directory, SessionManifest.FileName));

            if (_previousGcMode is { } mode) GCSettings.LatencyMode = mode;
            if (_ownsScanner && _scanner is IDisposable disposable) disposable.Dispose();
            SetState(RecorderState.Stopped, null);
            return _manifest;
        }
    }

    public void Dispose()
    {
        if (_state is not (RecorderState.NotStarted or RecorderState.Stopped)) Stop();
        _writer?.Dispose();
    }

    /// <summary>
    /// Asks the controller to stop the running stream and start a new one at its next tick, for example after the
    /// PC wakes from sleep (docs/architecture.md, "Sleep and resume"). Does nothing if no stream is running then. Any thread.
    /// </summary>
    public void RestartCapture(string reason) => _restartReason = reason;

    /// <summary>Adds a line to the session's events.jsonl, in order with the audio. Any thread.</summary>
    public void Note(string type, string? detail = null) =>
        _writer?.Note(type, detail is null ? null : new JsonObject { ["detail"] = detail });

    /// <summary>One controller step: find the target, start, stop or restart the stream, run the watchdog.</summary>
    internal void Tick()
    {
        if (!Monitor.TryEnter(_gate)) return; // the previous tick, or Stop, is still running
        try
        {
            TickLocked();
        }
        catch (Exception ex)
        {
            RecordError($"The recording controller failed: {ex.Message}");
        }
        finally
        {
            Monitor.Exit(_gate);
        }
    }

    private void TickLocked()
    {
        if (_state is RecorderState.NotStarted or RecorderState.Stopped or RecorderState.Faulted) return;
        var writer = _writer!;
        long now = QpcClock.NowHns();
        long sinceLastTick = _lastTickHns == 0 ? 0 : now - _lastTickHns;
        _lastTickHns = now;

        if (writer.Failure is { } writerFailure)
        {
            StopStream("writing failed");
            RecordError(writerFailure);
            SetState(RecorderState.Faulted, writerFailure);
            return;
        }

        if (CheckSpace(now) is { } noSpace)
        {
            StopStream("the disk is nearly full");
            RecordError(noSpace);
            SetState(RecorderState.Faulted, noSpace);
            return;
        }

        TargetScan scan;
        try
        {
            scan = _scanner.Scan();
            _scanWarned = false;
        }
        catch (Exception ex)
        {
            if (!_scanWarned) RaiseWarning(RecorderWarningKind.ScanFailed, $"Looking for {_manifest.TargetProcessName} failed: {ex.Message}");
            _scanWarned = true;
            return;
        }

        var choice = TargetSelector.Choose(scan, _target?.Identity);
        var target = choice is null ? null : TargetSelector.Describe(scan, choice);

        // Stop a stream whose target exited or was replaced, or that failed by itself.
        if (_stream is { } stream)
        {
            if (target is null || target.ProcessId != stream.ProcessId)
            {
                StopStream(target is null ? "target exited" : $"target changed to PID {target.ProcessId}");
            }
            else if (!stream.IsRunning)
            {
                RecordError($"Capture of PID {stream.ProcessId} stopped: {stream.Failure ?? "the capture thread ended"}. Restarting it.");
                _stream = null;
                stream.Dispose();
            }
            else if (_restartReason is { } why)
            {
                writer.Note("capture-restart", new JsonObject { ["pid"] = stream.ProcessId, ["reason"] = why });
                StopStream(why);
                _watchdog.Reset();
            }
            else if (IsStalled(writer, sinceLastTick))
            {
                double quiet = _quietHns / (double)QpcClock.UnitsPerSecond;
                writer.Note("stream-stalled", new JsonObject
                {
                    ["pid"] = stream.ProcessId,
                    ["stream"] = stream.Stream,
                    ["quietMs"] = Math.Round(quiet * 1000),
                });
                // One error per episode: a stream that keeps stalling is restarted less and less often, quietly.
                if (!_stalling) RecordError($"Capture of PID {stream.ProcessId} delivered no audio for {quiet:0.#} s. Restarting it.");
                _stalling = true;
                _stallLimitHns = Math.Min(_stallLimitHns * 2, MaxStallLimitHns);
                StopStream($"no audio for {quiet:0.#} s");
            }
        }
        _restartReason = null;

        UpdateTarget(target);
        if (target is null)
        {
            SetState(RecorderState.WaitingForTarget, $"looking for {_manifest.TargetProcessName}");
            return;
        }

        if (_stream is null)
        {
            if (now < _nextAttemptHns) return;
            var newStream = _streamFactory.Create(target.ProcessId, target.ProcessName, _nextStream, writer);
            try
            {
                newStream.Start();
            }
            catch (Exception ex)
            {
                newStream.Dispose();
                _startFailures++;
                _nextAttemptHns = now + Math.Min(10, 1L << Math.Min(_startFailures - 1, 4)) * QpcClock.UnitsPerSecond;
                writer.Note("stream-start-failed", new JsonObject
                {
                    ["pid"] = target.ProcessId,
                    ["process"] = target.ProcessName,
                    ["error"] = ex.Message,
                    ["attempt"] = _startFailures,
                });
                if (_startFailures == 1) RecordError(ex.Message);
                SetState(RecorderState.Retrying, ex.Message);
                return;
            }
            _stream = newStream;
            _nextStream++;
            _startFailures = 0;
            _nextAttemptHns = 0;
            _lastReceived = writer.PacketsReceived;
            _quietHns = 0;
        }
        SetState(RecorderState.Capturing, $"{target.ProcessName} (PID {target.ProcessId})");

        CheckMixer(target);
        int? capturedPeak = writer.TakePeak();
        if (_watchdog.Tick(target.Session?.MeterPeak, capturedPeak))
        {
            RaiseWarning(RecorderWarningKind.SilentWhilePlaying,
                $"{target.ProcessName} is playing (its meter shows {LevelReading.ToDb(target.Session!.MeterPeak):F0} dBFS) " +
                $"but the capture has been silent for {_watchdog.RequiredTicks} checks. If this persists, Windows may be " +
                "protecting the stream: stop recording. Don't look for a workaround.");
        }
    }

    /// <summary>
    /// Whether the running stream has handed over no packet for the current stall limit. Each tick adds the time since
    /// the last one, but at most half the stall timeout, so the gap after sleep (when the timer doesn't run) or ticks
    /// bunched up on a busy thread pool can't set it off alone.
    /// </summary>
    private bool IsStalled(CaptureWriter writer, long sinceLastTick)
    {
        if (_stallTimeoutHns <= 0) return false;
        long received = writer.PacketsReceived;
        if (received != _lastReceived)
        {
            _lastReceived = received;
            _quietHns = 0;
            if (_stalling)
            {
                _stalling = false;
                _stallLimitHns = _stallTimeoutHns;
                writer.Note("stall-ended");
            }
            return false;
        }
        _quietHns += Math.Min(sinceLastTick, _stallTimeoutHns / 2);
        return _quietHns >= _stallLimitHns;
    }

    /// <summary>Runs the space check when it is due; returns its reason to stop, or null.</summary>
    private string? CheckSpace(long now)
    {
        if (_options.SpaceCheck is not { } check || now - _lastSpaceCheckHns < _options.SpaceCheckInterval.Ticks) return null;
        _lastSpaceCheckHns = now;
        try
        {
            return check();
        }
        catch (Exception ex)
        {
            // Not knowing the free space is no reason to stop recording.
            if (!_spaceCheckWarned) _writer?.Note("space-check-failed", new JsonObject { ["error"] = ex.Message });
            _spaceCheckWarned = true;
            return null;
        }
    }

    private void CheckMixer(TargetInfo target)
    {
        if (target.Session is not { } session) return;
        if (session.Muted || session.Volume <= 0.001f)
        {
            if (!_volumeChecked)
                RaiseWarning(RecorderWarningKind.MutedInMixer,
                    $"{target.ProcessName} is {(session.Muted ? "muted" : "at 0%")} in the Windows volume mixer, so the recording is silent.");
            _volumeChecked = true;
        }
        else if (session.Volume < 0.995f)
        {
            if (!_volumeChecked)
                RaiseWarning(RecorderWarningKind.MixerVolumeBelowFull,
                    $"{target.ProcessName} is at {session.Volume * 100:F0}% in the Windows volume mixer; set it to 100%, because it scales the recording.");
            _volumeChecked = true;
        }
    }

    private void UpdateTarget(TargetInfo? target)
    {
        var previous = _target;
        _target = target;
        if (previous?.Identity == target?.Identity) return;

        if (previous is not null)
            _writer!.Note("target-lost", new JsonObject { ["pid"] = previous.ProcessId, ["process"] = previous.ProcessName });
        if (target is not null)
        {
            _writer!.Note("target-found", new JsonObject
            {
                ["pid"] = target.ProcessId,
                ["process"] = target.ProcessName,
                ["started"] = target.Process.StartTimeUtc?.ToString("O"),
                ["device"] = target.Session?.DeviceName,
                ["session"] = target.Session?.State.ToString(),
                ["volume"] = target.Session?.Volume,
                ["muted"] = target.Session?.Muted,
            });
            _volumeChecked = false;
            _startFailures = 0;
            _nextAttemptHns = 0;
            _stalling = false;
            _stallLimitHns = _stallTimeoutHns;
        }
        TargetChanged?.Invoke(this, target);
    }

    private void StopStream(string reason)
    {
        if (_stream is not { } stream) return;
        _stream = null;
        try
        {
            stream.Stop(reason);
        }
        finally
        {
            stream.Dispose();
        }
    }

    private void SetState(RecorderState state, string? detail)
    {
        if (_state == state) return;
        _state = state;
        StateChanged?.Invoke(this, new RecorderStatus(state, detail));
    }

    private void OnLevel(LevelReading reading)
    {
        lock (_levelLock) _lastLevel = reading;
        LevelUpdated?.Invoke(this, reading);
    }

    private void RaiseWarning(RecorderWarningKind kind, string message)
    {
        _warnings.Add(message);
        _writer?.Note("warning", new JsonObject { ["kind"] = kind.ToString(), ["message"] = message });
        Warning?.Invoke(this, new RecorderWarning(kind, message));
    }

    private void RecordError(string message)
    {
        _errors.Add(message);
        _writer?.Note("error", new JsonObject { ["message"] = message });
    }
}
