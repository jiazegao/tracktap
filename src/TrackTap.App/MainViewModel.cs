using System.Collections.ObjectModel;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using TrackTap.Core;
using TrackTap.Core.Capture;
using TrackTap.Core.Hosting;
using TrackTap.Core.Library;
using TrackTap.Core.Locator;
using TrackTap.Core.Metadata;
using TrackTap.Core.Monitoring;
using TrackTap.Core.Mp3;
using TrackTap.Core.Recording;
using TrackTap.Core.Segmenting;

namespace TrackTap.App;

/// <summary>What the view models ask of the app: windows, notifications and messages.</summary>
public interface IShell
{
    bool IsMainWindowVisible { get; }

    void ShowMainWindow();

    void ShowSettings();

    /// <param name="startAfter">Offer "Start recording" at the bottom: the user pressed Start before ticking it.</param>
    void ShowChecklist(bool startAfter);

    /// <summary>A tray balloon (a toast on Windows 11).</summary>
    void Notify(string title, string text, bool warning);

    void ShowMessage(string title, string text, bool warning);

    /// <summary>Asks before something that deletes or can't be undone; true for OK.</summary>
    bool Confirm(string title, string text);

    /// <summary>The main window's handle, for a question Windows itself asks; 0 if it has none.</summary>
    nint MainWindowHandle { get; }
}

public enum RunState
{
    Idle,
    Starting,
    Waiting,
    Recording,
    Retrying,
    Stopping,
}

/// <summary>
/// The main window and tray icon's state (docs/architecture.md): one <see cref="RecordingRun"/> at a time, started and
/// stopped on the thread pool. The engine's events are posted to the UI thread; the level is polled at 30 Hz and the
/// rest at 4 Hz. While nothing is recorded and the window shows, the lists of apps and media sessions are read
/// again every 2 s, on the thread pool.
/// </summary>
public sealed class MainViewModel : ObservableObject
{
    private const double MeterFloorDb = -60;
    private const double MeterFallDbPerSecond = 20;
    private const double PeakHoldSeconds = 1.5;

    private readonly AppPaths _paths;
    private readonly FileLog _log;
    private readonly Dispatcher _dispatcher;
    private readonly DispatcherTimer _meterTimer;
    private readonly DispatcherTimer _statusTimer;
    private readonly DispatcherTimer _choicesTimer;
    private readonly AudioAppScanner _appScanner = new();
    private readonly RetryLog _choicesLog;
    private bool _refreshingChoices;
    private bool _syncingChoices;
    private IReadOnlyList<AudioApp> _audioApps = [];
    private IReadOnlyList<(MediaSessionInfo Session, string Name)> _mediaSessions = [];
    private AppChoice? _selectedApp;
    private TrackNameChoice? _selectedTrackNames;
    private string _choiceHint = "";
    private string _trackNamesText = "";
    private string? _shownTrackSource;
    private bool _trackSourceShown;
    private string _recordingName = "the app";
    private IShell? _shell;
    private RecordingRun? _run;
    private Task? _stopTask;
    private RunState _state = RunState.Idle;
    private string _statusText = "Not recording";
    private string _statusDetail = "Choose the app to record, press Start, then play something in it.";
    private string _elapsedText = "";
    private string _songsText = "";
    private string _nowTitle = "";
    private string _nowLine = "";
    private ImageSource? _nowCover;
    private string? _shownTrackKey;
    private bool _coverPending;
    private string _mixerText = "";
    private string _warningText = "";
    private double _leftDb = MeterFloorDb, _rightDb = MeterFloorDb, _leftPeakDb = MeterFloorDb, _rightPeakDb = MeterFloorDb;
    private double _leftPeakAge, _rightPeakAge;
    private long _lastMeterTicks = Stopwatch.GetTimestamp();
    private int _audioLost;
    private int _songsSaved;
    private List<InterruptedSession> _interrupted = [];
    private string _recoveryText = "";
    private bool _recoveryBusy;
    private bool _recoveryFinished;

    public MainViewModel(AppPaths paths, RecorderSettings settings, FileLog log, Dispatcher dispatcher)
    {
        _paths = paths;
        _log = log;
        _choicesLog = new RetryLog(log, "Reading the app list");
        _dispatcher = dispatcher;
        Settings = settings;
        _meterTimer = new DispatcherTimer(TimeSpan.FromMilliseconds(33), DispatcherPriority.Render, (_, _) => UpdateMeter(), dispatcher) { IsEnabled = false };
        _statusTimer = new DispatcherTimer(TimeSpan.FromMilliseconds(250), DispatcherPriority.Background, (_, _) => UpdateStatus(), dispatcher) { IsEnabled = false };
        _choicesTimer = new DispatcherTimer(TimeSpan.FromSeconds(2), DispatcherPriority.Background, (_, _) => OnChoicesTick(), dispatcher) { IsEnabled = false };
        StartStopCommand = new RelayCommand(StartStop, () => _state != RunState.Starting && _state != RunState.Stopping);
        OpenLibraryCommand = new RelayCommand(OpenLibrary);
        SettingsCommand = new RelayCommand(() => _shell?.ShowSettings());
        ChecklistCommand = new RelayCommand(() => _shell?.ShowChecklist(startAfter: false));
        PlayCommand = new RelayCommand(p => Open(p as SongItem, select: false), p => p is SongItem { CanOpen: true });
        ShowInFolderCommand = new RelayCommand(p => Open(p as SongItem, select: true), p => p is SongItem { CanOpen: true });
        DeleteCommand = new RelayCommand(p => Delete(p as SongItem), p => p is SongItem { CanOpen: true });
        RecoverCommand = new RelayCommand(() => _ = RecoverAsync(), () => CanRecover);
        DiscardRecoveryCommand = new RelayCommand(() => _ = DiscardRecoveryAsync(), () => CanRecover);
        DismissRecoveryCommand = new RelayCommand(() => SetRecovery("", finished: false));
        // Until the first scan, the lists hold what the settings remember.
        ApplyChoices([], []);
    }

    public void Attach(IShell shell) => _shell = shell;

    public RecorderSettings Settings { get; private set; }

    public AppPaths Paths => _paths;

    public RelayCommand StartStopCommand { get; }
    public RelayCommand OpenLibraryCommand { get; }
    public RelayCommand SettingsCommand { get; }
    public RelayCommand ChecklistCommand { get; }
    public RelayCommand PlayCommand { get; }
    public RelayCommand ShowInFolderCommand { get; }
    public RelayCommand DeleteCommand { get; }
    public RelayCommand RecoverCommand { get; }
    public RelayCommand DiscardRecoveryCommand { get; }
    public RelayCommand DismissRecoveryCommand { get; }

    public ObservableCollection<SongItem> Songs { get; } = [];

    /// <summary>The apps that have audio sessions, plus the chosen one if it isn't running.</summary>
    public ObservableCollection<AppChoice> Apps { get; } = [];

    /// <summary>Automatic, each media session there is now, and None.</summary>
    public ObservableCollection<TrackNameChoice> TrackNameChoices { get; } = [];

    /// <summary>The app to record. Choosing one saves it; it applies to the next recording.</summary>
    public AppChoice? SelectedApp
    {
        get => _selectedApp;
        set
        {
            if (!Set(ref _selectedApp, value)) return;
            OnPropertyChanged(nameof(HasNoApp));
            if (_syncingChoices || value is null || SameApp(value.FileName, Settings.TargetApp)) return;
            var settings = Settings.Clone();
            settings.TargetApp = value.FileName;
            settings.TargetAppName = value.Name;
            ApplySettings(settings);
            // The hint and Automatic's match follow the new app. Later, because the list is mid-selection now.
            _dispatcher.BeginInvoke(() => ApplyChoices(_audioApps, _mediaSessions));
        }
    }

    public bool HasNoApp => _selectedApp is null;

    /// <summary>Where track names come from. Choosing saves it; it applies to the next recording.</summary>
    public TrackNameChoice? SelectedTrackNames
    {
        get => _selectedTrackNames;
        set
        {
            if (!Set(ref _selectedTrackNames, value)) return;
            if (_syncingChoices || value is null || value.Value.Equals(Settings.TrackNames, StringComparison.OrdinalIgnoreCase)) return;
            var settings = Settings.Clone();
            settings.TrackNames = value.Value;
            ApplySettings(settings);
            _dispatcher.BeginInvoke(() => ApplyChoices(_audioApps, _mediaSessions));
        }
    }

    /// <summary>The two lists can be changed: nothing is being recorded.</summary>
    public bool CanChoose => _state == RunState.Idle;

    /// <summary>A list is open; it isn't refreshed under the pointer.</summary>
    public bool AppListOpen { get; set; }

    public bool TrackListOpen { get; set; }

    /// <summary>One sentence under the lists: what to do next, or where the track names will come from.</summary>
    public string ChoiceHint
    {
        get => _choiceHint;
        private set
        {
            if (Set(ref _choiceHint, value)) OnPropertyChanged(nameof(HasChoiceHint));
        }
    }

    public bool HasChoiceHint => _choiceHint.Length > 0 && _state == RunState.Idle;

    /// <summary>While recording: where the track names come from.</summary>
    public string TrackNamesText { get => _trackNamesText; private set => Set(ref _trackNamesText, value); }

    public RunState State
    {
        get => _state;
        private set
        {
            if (!Set(ref _state, value)) return;
            OnPropertyChanged(nameof(IsRunning));
            OnPropertyChanged(nameof(CanChoose));
            OnPropertyChanged(nameof(HasChoiceHint));
            OnPropertyChanged(nameof(StartStopText));
            OnPropertyChanged(nameof(StatusBrush));
            OnPropertyChanged(nameof(IconState));
            RelayCommand.Refresh();
        }
    }

    /// <summary>A recording is under way (from starting until it has stopped).</summary>
    public bool IsRunning => _state != RunState.Idle;

    public string StartStopText => _state switch
    {
        RunState.Idle => "Start recording",
        RunState.Starting => "Starting…",
        RunState.Stopping => "Saving songs…",
        _ => "Stop recording",
    };

    public IconState IconState => _state switch
    {
        RunState.Recording => IconState.Recording,
        RunState.Waiting or RunState.Retrying => IconState.Waiting,
        RunState.Starting or RunState.Stopping => IconState.Busy,
        _ => IconState.Idle,
    };

    public Brush StatusBrush => Frozen(AppIcons.ColorOf(IconState));

    public string StatusText { get => _statusText; private set => Set(ref _statusText, value); }

    public string StatusDetail { get => _statusDetail; private set => Set(ref _statusDetail, value); }

    public string ElapsedText { get => _elapsedText; private set => Set(ref _elapsedText, value); }

    public string SongsText { get => _songsText; private set => Set(ref _songsText, value); }

    public string NowTitle { get => _nowTitle; private set => Set(ref _nowTitle, value); }

    public string NowLine { get => _nowLine; private set => Set(ref _nowLine, value); }

    public ImageSource? NowCover { get => _nowCover; private set => Set(ref _nowCover, value); }

    public string MixerText { get => _mixerText; private set => Set(ref _mixerText, value); }

    public string WarningText
    {
        get => _warningText;
        private set
        {
            if (Set(ref _warningText, value)) OnPropertyChanged(nameof(HasWarning));
        }
    }

    public bool HasWarning => _warningText.Length > 0;

    /// <summary>The bar about interrupted recordings (docs/architecture.md, "Interrupted recordings"); empty hides it.</summary>
    public string RecoveryText => _recoveryText;

    public bool HasRecovery => _recoveryText.Length > 0;

    /// <summary>Interrupted recordings are waiting for Save or Discard.</summary>
    public bool CanRecover => _interrupted.Count > 0 && !_recoveryBusy;

    /// <summary>Saving them has finished; the bar shows the result until OK.</summary>
    public bool RecoveryFinished => _recoveryFinished;

    public string RecoverButtonText => _interrupted.Count > 1 ? "Save their songs" : "Save its songs";

    public double LeftDb { get => _leftDb; private set => Set(ref _leftDb, value); }
    public double RightDb { get => _rightDb; private set => Set(ref _rightDb, value); }
    public double LeftPeakDb { get => _leftPeakDb; private set => Set(ref _leftPeakDb, value); }
    public double RightPeakDb { get => _rightPeakDb; private set => Set(ref _rightPeakDb, value); }

    /// <summary>Where the songs go: the library folder, or the folder set for "All in one folder".</summary>
    public string LibraryFolder => Settings.SongsFolder;

    /// <summary>"High (VBR -V 2, about 190 kbps)", or "Custom (160 kbps constant, 6 dB quieter)".</summary>
    public string QualityText => $"{Mp3Presets.Matching(Settings.Mp3)?.Name ?? "Custom"} ({Settings.Mp3.Describe()})";

    /// <summary>Saves new settings; they apply from the next recording.</summary>
    public void ApplySettings(RecorderSettings settings)
    {
        settings.Save(_paths);
        Settings = settings;
        _log.Write($"Settings saved: recording {(settings.HasTarget ? $"{settings.TargetName} ({settings.TargetApp})" : "no app yet")}, track names {settings.TrackNames}; " +
                   $"sound without a track {(settings.KeepUntitled ? "kept" : "not kept")}; library {settings.SongsFolder}; {settings.Mp3}; incomplete songs " +
                   $"{(settings.KeepIncomplete ? $"kept if at least {settings.MinimumIncompleteSeconds:0.#} s" : "not kept")}; lookup " +
                   $"{(settings.LookupEnabled ? $"on ({settings.LookupCountries})" : "off")}; raw recordings {(settings.KeepRawRecordings ? "kept" : "deleted")} in {settings.RecordingsFolder}");
        OnPropertyChanged(nameof(LibraryFolder));
        OnPropertyChanged(nameof(QualityText));
    }

    public void MarkChecklistDone(bool done)
    {
        if (Settings.ChecklistDone == done) return;
        var settings = Settings.Clone();
        settings.ChecklistDone = done;
        ApplySettings(settings);
    }

    public void StartStop()
    {
        if (_state == RunState.Idle) RequestStart();
        else if (_state is RunState.Waiting or RunState.Recording or RunState.Retrying) _ = StopAsync("you pressed Stop");
    }

    /// <summary>Start, unless no app is chosen, or the checklist hasn't been done yet: then it is shown first.</summary>
    public void RequestStart()
    {
        if (!HasTargetOrAsk()) return;
        if (!Settings.ChecklistDone)
        {
            _shell?.ShowChecklist(startAfter: true);
            return;
        }
        _ = StartAsync();
    }

    private bool HasTargetOrAsk()
    {
        if (Settings.HasTarget) return true;
        _shell?.ShowMainWindow();
        _shell?.ShowMessage("Choose an app", "Choose the app to record in the list at the top of the window.\n\n" +
                                             "An app appears there once it has played a sound.", warning: false);
        return false;
    }

    public async Task StartAsync()
    {
        if (_state != RunState.Idle || !HasTargetOrAsk()) return;
        var problems = Settings.Validate();
        if (problems.Count > 0)
        {
            _shell?.ShowMessage("Check the settings", "Recording can't start until these are fixed:\n\n• " + string.Join("\n• ", problems), warning: true);
            _shell?.ShowSettings();
            return;
        }

        var settings = Settings.Clone();
        var space = await Task.Run(() => DiskSpace.BeforeStart(settings.RecordingsFolder, settings.SongsFolder));
        if (space.Verdict == SpaceVerdict.TooLow)
        {
            _log.Write($"Not starting: {space.Message}");
            _shell?.ShowMessage("Not enough disk space", space.Message!, warning: true);
            return;
        }
        if (_state != RunState.Idle) return;

        State = RunState.Starting;
        _recordingName = settings.TargetName;
        _trackSourceShown = false;
        TrackNamesText = "";
        StatusText = "Starting…";
        StatusDetail = "";
        WarningText = "";
        _audioLost = 0;
        _songsSaved = 0;
        Songs.Clear();
        UpdateSongsText();
        RecordingRun? run = null;
        try
        {
            string session = NewSessionDirectory(settings.RecordingsFolder);
            // Core Audio objects must not be created on this (STA) thread, so the run is built and started on the pool.
            run = await Task.Run(() => new RecordingRun(new RecordingRunOptions
            {
                SessionDirectory = session,
                Export = settings.ToExportOptions(logPath: null),
                Lookup = settings.ToLookupOptions(_paths),
                KeepRawAudio = settings.KeepRawRecordings,
                TargetProcessName = settings.TargetApp,
                TargetDisplayName = settings.TargetName,
                TrackNames = settings.TrackNames,
            }));
            // The run is current before it starts, so the first events it posts aren't taken for a stale run's.
            _run = run;
            Hook(run);
            StatusText = $"Waiting for {_recordingName}";
            StatusDetail = $"Play something in {_recordingName}.";
            await Task.Run(run.Start);
        }
        catch (Exception ex)
        {
            _log.Write($"Couldn't start recording: {ex}");
            _run = null;
            if (run is not null) await Task.Run(run.Dispose);
            State = RunState.Idle;
            StatusText = "Not recording";
            StatusDetail = "Recording couldn't start.";
            _shell?.ShowMessage("Couldn't start recording", ex.Message, warning: true);
            return;
        }

        if (_state == RunState.Starting) State = RunState.Waiting;
        if (space.Verdict == SpaceVerdict.Low && WarningText.Length == 0) WarningText = space.Message!;
        _meterTimer.Start();
        _statusTimer.Start();
        _log.Write($"Recording started: {settings.TargetName} ({settings.TargetApp}), track names {settings.TrackNames}; session {run.SessionDirectory}; library {settings.SongsFolder}; {settings.Mp3}; lookup " +
                   $"{(settings.LookupEnabled ? $"on ({settings.LookupCountries})" : "off")}" +
                   (space.Verdict == SpaceVerdict.Low ? $"; {space.Message}" : ""));
    }

    /// <summary>Stops recording and waits for the last songs to be saved.</summary>
    public Task StopAsync(string reason)
    {
        if (_stopTask is not null) return _stopTask;
        if (_run is not { } run) return Task.CompletedTask;
        _stopTask = StopCoreAsync(run, reason);
        return _stopTask;
    }

    private async Task StopCoreAsync(RecordingRun run, string reason)
    {
        State = RunState.Stopping;
        StatusText = "Saving songs…";
        StatusDetail = "The last song is being cut and written.";
        _log.Write($"Stopping: {reason}");
        RunSummary? summary = null;
        try
        {
            summary = await Task.Run(run.Stop);
        }
        catch (Exception ex)
        {
            _log.Write($"Stopping failed: {ex}");
            _shell?.ShowMessage("Stopping failed", ex.Message, warning: true);
        }
        finally
        {
            await Task.Run(run.Dispose);
            _meterTimer.Stop();
            _statusTimer.Stop();
            _run = null;
            _stopTask = null;
            ResetNowPlaying();
            LeftDb = RightDb = LeftPeakDb = RightPeakDb = MeterFloorDb;
            MixerText = "";
            TrackNamesText = "";
            State = RunState.Idle;
            StatusText = "Not recording";
        }
        if (summary is null)
        {
            StatusDetail = "The recording stopped with an error; see the log.";
            return;
        }
        string text = Summarize(summary);
        StatusDetail = text;
        _ = RefreshChoicesAsync();
        _log.Write($"Recording stopped ({reason}): {text.TrimEnd('.')}; session {run.SessionDirectory}" +
                   $"{(summary.RawAudioDeleted ? $" (raw audio deleted, {summary.RawAudioBytes / 1e6:F0} MB)" : "")}");
        if (_shell is { IsMainWindowVisible: false } shell) shell.Notify("Recording stopped", text, warning: summary.Failed > 0);
    }

    /// <summary>For Windows shutting down: stop and save what can be saved within <paramref name="timeout"/>.</summary>
    public void StopForShutdown(TimeSpan timeout)
    {
        if (_run is not { } run) return;
        _log.Write("Windows is ending the session; stopping the recording.");
        try
        {
            Task.Run(run.Stop).Wait(timeout);
        }
        catch (AggregateException ex)
        {
            _log.Write($"Stopping at shutdown failed: {ex.InnerException?.Message}");
        }
    }

    private static string Summarize(RunSummary s)
    {
        int untitled = s.Songs.Count(r => r.Outcome == ExportOutcome.Written && r.Segment.Status == SegmentStatus.Untitled);
        int songs = s.Written - untitled, incomplete = s.Written - s.Complete - untitled;
        var parts = new List<string> { $"{songs} song{(songs == 1 ? "" : "s")} saved" };
        if (incomplete > 0) parts.Add($"{incomplete} of them incomplete");
        if (untitled > 0) parts.Add($"{untitled} recording{(untitled == 1 ? "" : "s")} without a track name saved");
        if (s.Discarded > 0) parts.Add($"{s.Discarded} not kept");
        if (s.Failed > 0) parts.Add($"{s.Failed} failed");
        if (s.Manifest.Totals.AudibleLosses > 0) parts.Add($"audio lost {s.Manifest.Totals.AudibleLosses} time(s)");
        return string.Join(", ", parts) + ".";
    }

    /// <summary>Subscribes to the run's events; each handler only logs or posts to the UI thread.</summary>
    private void Hook(RecordingRun run)
    {
        run.Capture.StateChanged += (_, s) => Post(run, () => OnCaptureState(s));
        run.Capture.TargetChanged += (_, t) => Post(run, () => OnTarget(t));
        run.Capture.Warning += (_, w) =>
        {
            _log.Write($"Warning: {w.Message}");
            Post(run, () => OnWarning(w));
        };
        run.Capture.AudioLost += (_, j) =>
        {
            _log.Write($"Audio lost: {j.JumpMs:F1} ms at session frame {j.SessionFrame}");
            Post(run, () =>
            {
                _audioLost++;
                WarningText = $"Audio was lost {_audioLost} time{(_audioLost == 1 ? "" : "s")}; the songs it fell in are marked incomplete.";
            });
        };
        run.Recorder.Note += (_, note) => _log.Write($"Note: {note}");
        run.SongFinished += (_, s) => _log.Write($"Song #{s.Number} cut: {s.Track?.ToString() ?? "(no track)"}, {s.Status}, {s.Seconds:F1} s");
        run.SongSaved += (_, r) =>
        {
            _log.Write($"Song #{r.Segment.Number} {r.Outcome.ToString().ToLowerInvariant()}: {r.RelativePath ?? r.Detail}; lookup {r.Lookup}");
            // Songs finish saving while the run stops, so they are shown whatever the current run is.
            _dispatcher.BeginInvoke(() => OnSongSaved(r, recovered: false));
        };
    }

    private void Post(RecordingRun run, Action action) => _dispatcher.BeginInvoke(() =>
    {
        if (ReferenceEquals(run, _run) && _state != RunState.Stopping && _state != RunState.Idle) action();
    });

    private void OnCaptureState(RecorderStatus status)
    {
        switch (status.State)
        {
            case RecorderState.WaitingForTarget:
                State = RunState.Waiting;
                StatusText = $"Waiting for {_recordingName}";
                StatusDetail = $"{_recordingName} isn't running. Open it and play something.";
                break;
            case RecorderState.Capturing:
                State = RunState.Recording;
                StatusText = "Recording";
                break;
            case RecorderState.Retrying:
                State = RunState.Retrying;
                StatusText = $"Reconnecting to {_recordingName}";
                StatusDetail = status.Detail ?? "";
                break;
            case RecorderState.Faulted:
                // Writing failed, or the disk is nearly full (DiskSpace.WhileRecording): the detail says which.
                WarningText = $"Recording stopped: {status.Detail}";
                _ = StopAsync($"the capture stopped: {status.Detail}");
                _shell?.ShowMessage("Recording stopped", $"{status.Detail}\n\nThe songs finished so far are saved.", warning: true);
                if (_shell is { IsMainWindowVisible: false } shell) shell.Notify("Recording stopped", status.Detail ?? "", warning: true);
                break;
        }
    }

    private void OnTarget(TargetInfo? target) =>
        _log.Write(target is null
            ? "Target: none"
            : $"Target: {target.ProcessName} PID {target.ProcessId}, session {target.Session?.State.ToString() ?? "none"}" +
              (target.Session is { } s ? $" on {s.DeviceName} ({s.DeviceFormat?.ToString() ?? "format unknown"}), mixer volume {s.Volume * 100:F0}%{(s.Muted ? ", muted" : "")}" : ""));

    private void OnWarning(RecorderWarning warning)
    {
        switch (warning.Kind)
        {
            case RecorderWarningKind.SilentWhilePlaying:
                // Ground rules: if the capture is silent while the app plays, stop and say so; no workaround.
                WarningText = $"Recording stopped: the capture was silent while {_recordingName} was playing.";
                _ = StopAsync("the capture was silent while the app played");
                string text = $"{_recordingName} is playing, but what TrackTap receives from Windows is silent, so recording was stopped.\n\n" +
                              $"This can happen if {_recordingName} protects its audio. TrackTap doesn't try to get around that.";
                _shell?.ShowMessage("Recording stopped", text, warning: true);
                _shell?.Notify("Recording stopped", $"The capture was silent while {_recordingName} played.", warning: true);
                break;
            case RecorderWarningKind.MutedInMixer:
            case RecorderWarningKind.MixerVolumeBelowFull:
                WarningText = warning.Message;
                break;
        }
    }

    private void OnSongSaved(ExportResult result, bool recovered)
    {
        var item = new SongItem(result) { CountsAsSaved = result.Outcome == ExportOutcome.Written && !recovered };
        Songs.Insert(0, item);
        if (item.CountsAsSaved) _songsSaved++;
        UpdateSongsText();
        if (result.Outcome == ExportOutcome.Failed) _shell?.Notify("A song couldn't be saved", $"{item.Title}: {result.Detail}", warning: true);
    }

    /// <summary>
    /// Windows is going to sleep or has woken (docs/architecture.md, "Sleep and resume"): noted in the log and the session;
    /// on waking the capture is restarted, since the old stream may be dead or deliver only silence.
    /// </summary>
    public void OnPowerChanged(bool resumed)
    {
        _log.Write(resumed ? "Windows woke from sleep" : "Windows is going to sleep");
        if (_run is not { } run) return;
        run.Capture.Note(resumed ? "power-resume" : "power-suspend");
        if (resumed) run.Capture.RestartCapture("Windows woke from sleep");
    }

    /// <summary>
    /// Looks for recordings that ended without being stopped (the app or Windows went down) and offers to save their
    /// songs in the bar. A recording has something to save if the app named a track in it, or, when sound without
    /// track names is kept, if it holds a few seconds of audio. The others are given up quietly, as Stop would.
    /// </summary>
    public async Task CheckInterruptedAsync(DateTimeOffset appStarted)
    {
        var settings = Settings.Clone();
        List<InterruptedSession> found;
        try
        {
            found = await Task.Run(() => SessionRecovery.Find(settings.RecordingsFolder, appStarted));
            foreach (var empty in found.Where(s => !WorthSaving(s, settings)))
            {
                bool deleted = await Task.Run(() => SessionRecovery.Discard(empty.Directory, settings.KeepRawRecordings));
                _log.Write($"Interrupted recording {empty.Directory} has no songs; set aside{(deleted ? ", raw audio deleted" : "")}");
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _log.Write($"Couldn't look for interrupted recordings: {ex.Message}");
            return;
        }
        _interrupted = found.Where(s => WorthSaving(s, settings)).ToList();
        if (_interrupted.Count == 0) return;
        foreach (var s in _interrupted)
            _log.Write($"Interrupted recording found: {s.Directory}, started {s.StartedUtc.ToLocalTime():yyyy-MM-dd HH:mm}, {s.Seconds / 60:F1} min, {s.SongsSaved} song(s) saved before it stopped");
        SetRecovery(Describe(_interrupted), finished: false);
        if (_shell is { IsMainWindowVisible: false } shell)
            shell.Notify("A recording was interrupted", "TrackTap stopped while recording. Open it to save the songs from that recording.", warning: true);
    }

    private static bool WorthSaving(InterruptedSession session, RecorderSettings settings) =>
        session.HasTracks || (settings.KeepUntitled && session.Seconds >= new SegmenterOptions().UntitledMinSeconds);

    private static string Describe(IReadOnlyList<InterruptedSession> sessions)
    {
        if (sessions.Count == 1)
        {
            var s = sessions[0];
            string saved = s.SongsSaved > 0 ? $"; {s.SongsSaved} song{(s.SongsSaved == 1 ? " was" : "s were")} saved before it stopped" : "";
            return $"TrackTap stopped while recording on {s.StartedUtc.ToLocalTime().ToString("d MMM 'at' HH:mm", CultureInfo.InvariantCulture)} " +
                   $"({Span(s.Seconds)} of audio{saved}). Save the rest of its songs?";
        }
        return $"TrackTap stopped during {sessions.Count} recordings ({Span(sessions.Sum(s => s.Seconds))} of audio in all). Save the rest of their songs?";
    }

    /// <summary>"35 s", "42 min", "1 h 12 min".</summary>
    private static string Span(double seconds) => seconds < 60 ? $"{seconds:F0} s"
        : seconds < 3600 ? $"{seconds / 60:F0} min"
        : $"{(int)(seconds / 3600)} h {(int)(seconds % 3600 / 60)} min";

    private void SetRecovery(string text, bool finished)
    {
        _recoveryText = text;
        _recoveryFinished = finished;
        if (text.Length == 0) _interrupted = [];
        OnPropertyChanged(nameof(RecoveryText));
        OnPropertyChanged(nameof(HasRecovery));
        OnPropertyChanged(nameof(CanRecover));
        OnPropertyChanged(nameof(RecoveryFinished));
        OnPropertyChanged(nameof(RecoverButtonText));
        RelayCommand.Refresh();
    }

    /// <summary>Saves the songs of the interrupted recordings with the current settings, in the background.</summary>
    private async Task RecoverAsync()
    {
        if (!CanRecover) return;
        var settings = Settings.Clone();
        var problems = settings.Validate();
        if (problems.Count > 0)
        {
            _shell?.ShowMessage("Check the settings", "The songs can't be saved until these are fixed:\n\n• " + string.Join("\n• ", problems), warning: true);
            return;
        }
        var sessions = _interrupted.ToList();
        _recoveryBusy = true;
        SetRecovery(sessions.Count == 1 ? "Saving the songs from the interrupted recording…" : "Saving the songs from the interrupted recordings…", finished: false);
        var results = new List<RecoveryResult>();
        string text;
        try
        {
            await Task.Run(() =>
            {
                using var lookup = settings.ToLookupOptions(_paths) is { } lookupOptions ? new ITunesLookup(lookupOptions) : null;
                foreach (var session in sessions)
                {
                    var export = settings.ToExportOptions(logPath: null) with { Lookup = lookup };
                    var result = SessionRecovery.Recover(session.Directory, export, settings.KeepRawRecordings, r =>
                    {
                        _log.Write($"Recovered song #{r.Segment.Number} {r.Outcome.ToString().ToLowerInvariant()}: {r.RelativePath ?? r.Detail}; lookup {r.Lookup}");
                        _dispatcher.BeginInvoke(() => OnSongSaved(r, recovered: true));
                    });
                    results.Add(result);
                    _log.Write($"Interrupted recording {session.Directory}: {result.Written} saved ({result.Written - result.Complete} incomplete), " +
                               $"{result.Discarded} not kept, {result.Failed} failed, {result.Skipped} already saved" +
                               $"{(result.RawAudioDeleted ? "; raw audio deleted" : "")}");
                    foreach (string note in result.Notes) _log.Write($"Note: {note}");
                }
            });
            int written = results.Sum(r => r.Written), incomplete = results.Sum(r => r.Written - r.Complete), failed = results.Sum(r => r.Failed);
            text = written == 0 && failed == 0
                ? "No more songs were found in the interrupted recording."
                : $"{written} song{(written == 1 ? "" : "s")} saved from the interrupted recording" +
                  (incomplete > 0 ? $", {incomplete} of them incomplete" : "") +
                  (failed > 0 ? $"; {failed} couldn't be saved (see the log)" : "") + ".";
        }
        catch (Exception ex)
        {
            _log.Write($"Saving the interrupted recording's songs failed: {ex}");
            text = $"Saving the songs failed: {ex.Message} The recording is kept, and offered again at the next start.";
        }
        _recoveryBusy = false;
        _interrupted = [];
        SetRecovery(text, finished: true);
    }

    private async Task DiscardRecoveryAsync()
    {
        if (!CanRecover) return;
        var sessions = _interrupted.ToList();
        bool keep = Settings.KeepRawRecordings;
        string what = sessions.Count == 1 ? "the interrupted recording" : $"the {sessions.Count} interrupted recordings";
        if (_shell is null || !_shell.Confirm("Discard", $"Discard {what}? The songs in it that weren't saved before TrackTap stopped won't be saved." +
                                             (keep ? "" : " Its raw audio is deleted."))) return;
        try
        {
            await Task.Run(() =>
            {
                foreach (var s in sessions) SessionRecovery.Discard(s.Directory, keep);
            });
            foreach (var s in sessions) _log.Write($"Interrupted recording {s.Directory} discarded");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _log.Write($"Discarding failed: {ex.Message}");
        }
        SetRecovery("", finished: false);
    }

    private void UpdateSongsText() => SongsText = _songsSaved == 0 ? "" : $"{_songsSaved} song{(_songsSaved == 1 ? "" : "s")} saved";

    private void UpdateStatus()
    {
        if (_run is not { } run) return;
        if (run.StartedUtc is { } started)
        {
            var t = DateTimeOffset.UtcNow - started;
            ElapsedText = $"{(int)t.TotalHours}:{t.Minutes:D2}:{t.Seconds:D2}";
        }

        var track = run.Recorder.NowPlaying;
        if (track?.Key != _shownTrackKey)
        {
            _shownTrackKey = track?.Key;
            NowTitle = track?.Title ?? "";
            NowLine = track?.ArtistLine ?? "";
            NowCover = null;
            _coverPending = track is not null;
        }
        if (_coverPending && track is not null && run.Recorder.CoverFor(track)?.Bytes is { } bytes)
        {
            NowCover = LoadImage(bytes);
            _coverPending = false;
        }

        var target = run.Capture.Target;
        if (target?.Session is { } session)
        {
            string device = session.DeviceFormat is { } f ? $"{session.DeviceName}, {f.SampleRate / 1000.0:0.#} kHz" : session.DeviceName;
            MixerText = session.Muted
                ? $"{_recordingName} is muted in the Windows mixer ({device})"
                : $"{_recordingName} at {session.Volume * 100:F0}% in the Windows mixer ({device})";
        }
        if (_state == RunState.Recording)
        {
            // Some players keep their stream running through pauses, and are inactive only with nothing loaded.
            StatusDetail = target?.Session is { State: SessionActivity.Active }
                ? $"Capturing {_recordingName}'s audio ({target.ProcessName}, PID {target.ProcessId})."
                : $"{_recordingName} isn't playing. Play something to record it.";
        }

        string? source = run.Recorder.TrackNamesAppId;
        if (!_trackSourceShown || source != _shownTrackSource)
        {
            _trackSourceShown = true;
            _shownTrackSource = source;
            TrackNamesText = source is not null ? $"Track names from {MediaSessions.DisplayName(source)}"
                : MediaSessionMatcher.None.Equals(Settings.TrackNames, StringComparison.OrdinalIgnoreCase)
                    ? "Track names are off: sound is saved as dated recordings"
                    : $"{_recordingName} isn't reporting tracks to Windows: its sound is saved as dated recordings";
            _log.Write($"Track names: {(source is null ? "no media session" : $"media session {source}")}");
        }
    }

    /// <summary>Starts refreshing the two lists; the main window exists now.</summary>
    public void StartChoices()
    {
        _choicesTimer.Start();
        _ = RefreshChoicesAsync();
    }

    private void OnChoicesTick()
    {
        if (_state == RunState.Idle && _shell is { IsMainWindowVisible: true } && !AppListOpen && !TrackListOpen) _ = RefreshChoicesAsync();
    }

    /// <summary>Reads the apps with audio sessions and the media sessions on the thread pool, then shows them.</summary>
    public async Task RefreshChoicesAsync()
    {
        if (_refreshingChoices) return;
        _refreshingChoices = true;
        try
        {
            var (apps, sessions) = await Task.Run(async () =>
            {
                // Core Audio stays off the UI thread: the scan needs an MTA thread, and the pool's are.
                var audioApps = _appScanner.Scan();
                var named = new List<(MediaSessionInfo, string)>();
                try
                {
                    foreach (var session in await MediaSessions.ListAsync()) named.Add((session, MediaSessions.DisplayName(session.AppId)));
                }
                catch (Exception)
                {
                    // Windows' media controls aren't available; the list offers Automatic and None only.
                }
                return (audioApps, named);
            });
            if (_state == RunState.Idle) ApplyChoices(apps, sessions);
            _choicesLog.Worked();
        }
        catch (Exception ex)
        {
            // Nothing awaits a refresh, so nothing may escape it. The next tick tries again.
            _choicesLog.Failed(ex);
        }
        finally
        {
            _refreshingChoices = false;
        }
    }

    private static bool SameApp(string a, string b) =>
        SystemTargetScanner.NormalizeName(a.Trim()).Equals(SystemTargetScanner.NormalizeName(b.Trim()), StringComparison.OrdinalIgnoreCase);

    /// <summary>Brings the two lists and the hint under them in line with what was scanned and what the settings say.</summary>
    private void ApplyChoices(IReadOnlyList<AudioApp> apps, IReadOnlyList<(MediaSessionInfo Session, string Name)> sessions)
    {
        _audioApps = apps;
        _mediaSessions = sessions;
        _syncingChoices = true;
        try
        {
            var wanted = apps.Select(a => new AppChoice(a.FileName, a.DisplayName,
                $"{a.FileName}, {(a.MeterPeak >= Core.Capture.SilenceWatchdog.PlayingMeterLevel ? "playing" : "quiet")}", ExeIcons.For(a.ImagePath))).ToList();
            var chosenApp = Settings.HasTarget ? apps.FirstOrDefault(a => SameApp(a.FileName, Settings.TargetApp)) : null;
            if (Settings.HasTarget && chosenApp is null)
                wanted.Add(new AppChoice(Settings.TargetApp, Settings.TargetName, $"{Settings.TargetApp}, not running", null));
            Sync(Apps, wanted, (x, y) => SameApp(x.FileName, y.FileName), (old, now) =>
            {
                old.Name = now.Name;
                old.Detail = now.Detail;
                old.Icon = now.Icon ?? old.Icon;
            });
            SelectedApp = Settings.HasTarget ? Apps.FirstOrDefault(a => SameApp(a.FileName, Settings.TargetApp)) : null;

            string setting = string.IsNullOrWhiteSpace(Settings.TrackNames) ? MediaSessionMatcher.Auto : Settings.TrackNames.Trim();
            var choices = new List<TrackNameChoice> { new(MediaSessionMatcher.Auto, "Automatic") };
            foreach (var (session, name) in sessions)
                choices.Add(new TrackNameChoice(session.AppId, session.Title.Length > 0 ? $"{name}: {session.Title}" : name));
            bool fixedSession = !setting.Equals(MediaSessionMatcher.Auto, StringComparison.OrdinalIgnoreCase)
                                && !setting.Equals(MediaSessionMatcher.None, StringComparison.OrdinalIgnoreCase);
            if (fixedSession && !sessions.Any(s => s.Session.AppId.Equals(setting, StringComparison.OrdinalIgnoreCase)))
                choices.Add(new TrackNameChoice(setting, $"{MediaSessions.ReadablePart(setting)} (not open)"));
            choices.Add(new TrackNameChoice(MediaSessionMatcher.None, "None"));
            Sync(TrackNameChoices, choices, (x, y) => x.Value.Equals(y.Value, StringComparison.OrdinalIgnoreCase), (old, now) => old.Label = now.Label);
            SelectedTrackNames = TrackNameChoices.FirstOrDefault(c => c.Value.Equals(setting, StringComparison.OrdinalIgnoreCase)) ?? TrackNameChoices[0];

            ChoiceHint = HintFor(apps, sessions, chosenApp, setting);
        }
        finally
        {
            _syncingChoices = false;
        }
    }

    /// <summary>What to do next, or where the chosen app's track names will come from.</summary>
    private string HintFor(IReadOnlyList<AudioApp> apps, IReadOnlyList<(MediaSessionInfo Session, string Name)> sessions, AudioApp? chosenApp, string setting)
    {
        if (!Settings.HasTarget)
            return apps.Count == 0
                ? "No app is making sound yet. Play something in the app you want to record, and it appears in the list."
                : "Choose the app to record.";
        string name = Settings.TargetName;
        if (setting.Equals(MediaSessionMatcher.None, StringComparison.OrdinalIgnoreCase))
            return $"Track names are off: {name}'s sound is saved as dated recordings.";
        var match = MediaSessionMatcher.Choose(sessions.Select(s => s.Session).ToList(), setting, Settings.TargetApp, chosenApp?.PackageFamilyName);
        if (match is not null)
        {
            string from = sessions.First(s => s.Session.AppId == match.AppId).Name;
            return match.Title.Length > 0 ? $"Track names come from {from}, which shows “{match.Title}” now." : $"Track names come from {from}.";
        }
        if (chosenApp is null) return $"{name} isn't running. Recording waits for it.";
        return $"{name} isn't reporting tracks to Windows yet. If it doesn't while it plays, its sound is saved as dated recordings.";
    }

    /// <summary>Makes a list hold the wanted items in order, changing it in place so a selection survives.</summary>
    private static void Sync<T>(ObservableCollection<T> list, IReadOnlyList<T> wanted, Func<T, T, bool> same, Action<T, T> update)
    {
        for (int i = list.Count - 1; i >= 0; i--)
            if (!wanted.Any(w => same(w, list[i]))) list.RemoveAt(i);
        for (int i = 0; i < wanted.Count; i++)
        {
            int at = -1;
            for (int j = i; j < list.Count && at < 0; j++)
                if (same(wanted[i], list[j])) at = j;
            if (at < 0)
            {
                list.Insert(i, wanted[i]);
                continue;
            }
            update(list[at], wanted[i]);
            if (at != i) list.Move(at, i);
        }
    }

    private void UpdateMeter()
    {
        long now = Stopwatch.GetTimestamp();
        double dt = (now - _lastMeterTicks) / (double)Stopwatch.Frequency;
        _lastMeterTicks = now;
        var level = _run?.Capture.LastLevel ?? default;
        // A reading older than half a second means no audio is arriving (not capturing): show silence.
        bool fresh = level.Hns > 0 && QpcClock.NowHns() - level.Hns < 5_000_000;
        double left = fresh ? Math.Max(MeterFloorDb, LevelReading.ToDb(level.PeakLeft)) : MeterFloorDb;
        double right = fresh ? Math.Max(MeterFloorDb, LevelReading.ToDb(level.PeakRight)) : MeterFloorDb;
        LeftDb = Ballistic(_leftDb, left, dt);
        RightDb = Ballistic(_rightDb, right, dt);
        (LeftPeakDb, _leftPeakAge) = Hold(_leftPeakDb, _leftPeakAge, left, dt);
        (RightPeakDb, _rightPeakAge) = Hold(_rightPeakDb, _rightPeakAge, right, dt);
    }

    /// <summary>Rises at once, falls at 20 dB a second.</summary>
    private static double Ballistic(double shown, double target, double dt) =>
        target >= shown ? target : Math.Max(target, shown - MeterFallDbPerSecond * dt);

    /// <summary>Holds a peak for 1.5 s, then lets it fall like the meter.</summary>
    private static (double Peak, double Age) Hold(double peak, double age, double level, double dt)
    {
        if (level >= peak) return (level, 0);
        age += dt;
        return age < PeakHoldSeconds ? (peak, age) : (Math.Max(level, peak - MeterFallDbPerSecond * dt), age);
    }

    private void ResetNowPlaying()
    {
        _shownTrackKey = null;
        _coverPending = false;
        NowTitle = "";
        NowLine = "";
        NowCover = null;
        ElapsedText = "";
    }

    private void OpenLibrary()
    {
        try
        {
            Directory.CreateDirectory(Settings.SongsFolder);
            Process.Start(new ProcessStartInfo(Settings.SongsFolder) { UseShellExecute = true });
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.ComponentModel.Win32Exception)
        {
            _shell?.ShowMessage("Couldn't open the library folder", ex.Message, warning: true);
        }
    }

    private void Open(SongItem? item, bool select)
    {
        if (item?.Path is not { } path || !File.Exists(path)) return;
        try
        {
            if (select) Process.Start("explorer.exe", $"/select,\"{path}\"");
            else Process.Start(new ProcessStartInfo(path) { UseShellExecute = true });
        }
        catch (System.ComponentModel.Win32Exception ex)
        {
            _shell?.ShowMessage("Couldn't open the song", ex.Message, warning: true);
        }
    }

    /// <summary>
    /// Moves a saved song's MP3 to the Recycle Bin, after asking, and takes it off the list. If the file is already gone,
    /// moved or deleted outside TrackTap, only the row goes. Nothing else changes: the session's songs.jsonl still lists
    /// the song, so recovering its recording won't save it again.
    /// </summary>
    private void Delete(SongItem? item)
    {
        if (item?.Path is not { } path) return;
        if (File.Exists(path))
        {
            if (_shell is null || !_shell.Confirm("Delete song", $"Move \"{item.Title}\" to the Recycle Bin?\n\n{path}")) return;
            try
            {
                if (!RecycleBin.Send(path, _shell.MainWindowHandle)) return;
            }
            catch (IOException ex)
            {
                _shell.ShowMessage("Couldn't delete the song", ex.Message, warning: true);
                return;
            }
            _log.Write($"Song #{item.Number} deleted: {path}");
        }
        Songs.Remove(item);
        if (item.CountsAsSaved && _songsSaved > 0)
        {
            _songsSaved--;
            UpdateSongsText();
        }
    }

    /// <summary>A new session folder under the recordings folder, named by the time: 20261212-203015.</summary>
    private static string NewSessionDirectory(string recordingsFolder)
    {
        string stem = Path.Combine(recordingsFolder, DateTime.Now.ToString("yyyyMMdd-HHmmss", System.Globalization.CultureInfo.InvariantCulture));
        string path = stem;
        for (int n = 2; Directory.Exists(path); n++) path = $"{stem}-{n}";
        return path;
    }

    public static ImageSource? LoadImage(byte[] bytes)
    {
        try
        {
            var image = new BitmapImage();
            image.BeginInit();
            image.CacheOption = BitmapCacheOption.OnLoad;
            image.DecodePixelWidth = 192;
            image.StreamSource = new MemoryStream(bytes);
            image.EndInit();
            image.Freeze();
            return image;
        }
        catch (Exception ex) when (ex is NotSupportedException or FileFormatException or InvalidOperationException or ArgumentException)
        {
            return null;
        }
    }

    private static SolidColorBrush Frozen(Color color)
    {
        var brush = new SolidColorBrush(color);
        brush.Freeze();
        return brush;
    }

    /// <summary>Sample state for --snapshot: a recording in progress with a few songs done.</summary>
    internal void LoadDemo(ImageSource cover)
    {
        State = RunState.Recording;
        StatusText = "Recording";
        _syncingChoices = true;
        Apps.Clear();
        Apps.Add(new AppChoice("HarborPlayer.exe", "Harbor Player", "HarborPlayer.exe, playing", null));
        Apps.Add(new AppChoice("browser.exe", "Web Browser", "browser.exe, quiet", null));
        SelectedApp = Apps[0];
        TrackNameChoices.Clear();
        TrackNameChoices.Add(new TrackNameChoice(MediaSessionMatcher.Auto, "Automatic"));
        TrackNameChoices.Add(new TrackNameChoice("HarborPlayer.exe", "Harbor Player: Glass Harbor"));
        TrackNameChoices.Add(new TrackNameChoice(MediaSessionMatcher.None, "None"));
        SelectedTrackNames = TrackNameChoices[0];
        _syncingChoices = false;
        StatusDetail = "Capturing Harbor Player's audio (HarborPlayer.exe, PID 25880).";
        ElapsedText = "0:42:17";
        NowTitle = "Glass Harbor";
        NowLine = "The Paper Lanterns — Night Ferries";
        NowCover = cover;
        MixerText = "Harbor Player at 100% in the Windows mixer (Speakers (Realtek Audio), 44.1 kHz)";
        TrackNamesText = "Track names from Harbor Player";
        LeftDb = -9.5;
        RightDb = -11.2;
        LeftPeakDb = -4.1;
        RightPeakDb = -5.3;
        foreach (var item in SongItem.Demo()) Songs.Add(item);
        _songsSaved = 3;
        UpdateSongsText();
    }

    /// <summary>Sample state for --snapshot: idle, with an app chosen that is playing.</summary>
    internal void LoadDemoIdle()
    {
        Settings = Settings.Clone();
        Settings.TargetApp = "HarborPlayer.exe";
        Settings.TargetAppName = "Harbor Player";
        ApplyChoices(
            [
                new AudioApp("HarborPlayer.exe", "Harbor Player", SessionActivity.Active, 0.4f, null, null),
                new AudioApp("browser.exe", "Web Browser", SessionActivity.Inactive, 0f, null, null),
            ],
            [(new MediaSessionInfo("HarborPlayer.exe", true, "Glass Harbor", "The Paper Lanterns"), "Harbor Player")]);
        StatusDetail = "Press Start, then play something in Harbor Player.";
    }

    /// <summary>Sample state for --snapshot: idle, with an interrupted recording waiting.</summary>
    internal void LoadDemoRecovery()
    {
        LoadDemoIdle();
        _interrupted = [new InterruptedSession(@"C:\demo", new DateTimeOffset(2026, 12, 12, 12, 30, 0, TimeSpan.Zero), 42 * 60, 9, true)];
        SetRecovery(Describe(_interrupted), finished: false);
    }
}
