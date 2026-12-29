using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Threading;
using TrackTap.Core.Hosting;
using Microsoft.Win32;

namespace TrackTap.App;

/// <summary>
/// The tray app (docs/architecture.md): one copy at a time; the main window hides to the tray when closed; Exit stops the
/// recording and waits for its songs. Implements <see cref="IShell"/> for the view models.
/// </summary>
public partial class App : Application, IShell
{
    private SingleInstance? _instance;
    private Installation? _installation;
    private FileLog? _log;
    private MainViewModel? _model;
    private MainWindow? _window;
    private TrayIcon? _tray;
    private SettingsWindow? _settingsWindow;
    private ChecklistWindow? _checklistWindow;
    private bool _exiting;
    private bool _toldAboutTray;

    public static string Version => typeof(App).Assembly.GetName().Version?.ToString(3) ?? "?";

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        var options = StartupOptions.Parse(e.Args);
        if (options.Snapshot is { } folder)
        {
            int code = Snapshot.Run(folder);
            Shutdown(code);
            return;
        }
        if (options.Check is { } report)
        {
            Shutdown(RunCheck(options, report));
            return;
        }

        // A --data-dir copy is for tests: it never touches the real Start menu or registry.
        var installation = options.DataDirectory is null ? new Installation(InstallLocations.Default) : null;
        if (options.Uninstall)
        {
            Shutdown(installation is null ? 2 : Setup.Uninstall(installation, options.Quiet));
            return;
        }
        if (installation is not null && (options.Install || Setup.ShouldOffer(options, installation)))
        {
            // Installed (the installed copy is starting), or --install failed: either way this copy is done.
            if (Setup.Install(installation, ask: !options.Install, options.Quiet) || options.Install)
            {
                Shutdown(0);
                return;
            }
        }

        _instance = SingleInstance.TryAcquire(options.DataDirectory,
            onShow: () => Dispatcher.BeginInvoke(ShowMainWindow),
            onExit: () => Dispatcher.BeginInvoke(() => _ = ExitAsync(confirm: false)));
        if (_instance is null)
        {
            // Another copy is running: ask it to show itself (or to exit), and leave.
            SingleInstance.Signal(options.DataDirectory, options.Exit);
            Shutdown(0);
            return;
        }
        if (options.Exit)
        {
            Shutdown(0);
            return;
        }

        var paths = options.DataDirectory is { } data ? AppPaths.Under(data) : AppPaths.Default;
        _log = new FileLog(paths.LogDirectory);
        _log.Write($"TrackTap {Version} starting from {Setup.ExePath}; settings in {paths.RoamingDirectory}, data in {paths.LocalDirectory}");
        int pruned = _log.Prune(days: 30);
        if (pruned > 0) _log.Write($"Deleted {pruned} log file(s) older than 30 days");
        _installation = installation;
        if (installation is not null && installation.IsInstalledExe(Setup.ExePath) && TryRepairStartWithWindows(installation))
            _log.Write("Start with Windows pointed to a copy that no longer exists; it now starts this one");
        DispatcherUnhandledException += OnDispatcherUnhandledException;
        AppDomain.CurrentDomain.UnhandledException += (_, args) => _log?.Write($"Unhandled error: {args.ExceptionObject}");
        TaskScheduler.UnobservedTaskException += (_, args) =>
        {
            _log?.Write($"Unobserved task error: {args.Exception}");
            args.SetObserved();
        };

        var (settings, problem) = RecorderSettings.Load(paths);
        if (problem is not null) _log.Write(problem);
        if (!File.Exists(paths.SettingsFile)) TrySave(settings, paths);

        _model = new MainViewModel(paths, settings, _log, Dispatcher);
        _model.Attach(this);
        _window = new MainWindow { DataContext = _model };
        _window.Closing += OnMainWindowClosing;
        _tray = new TrayIcon(_model, ShowMainWindow, ShowSettings, () => ShowChecklist(startAfter: false), () => _ = ExitAsync(confirm: true));
        SessionEnding += (_, _) => _model.StopForShutdown(TimeSpan.FromSeconds(20));
        SystemEvents.PowerModeChanged += OnPowerModeChanged;

        if (!options.Minimized) _window.Show();
        _model.StartChoices();
        if (problem is not null) ShowMessage("Settings", problem, warning: true);
        if (options.Start) _model.RequestStart();
        // Recordings from before this process started that never stopped: offer to save their songs.
        using (var self = Process.GetCurrentProcess()) _ = _model.CheckInterruptedAsync(self.StartTime.ToUniversalTime());
    }

    /// <summary>--check: the self-check, its report written to a file. 0 if every check passed, 1 if not, 2 if the report couldn't be written.</summary>
    private static int RunCheck(StartupOptions options, string reportPath)
    {
        var paths = options.DataDirectory is { } data ? AppPaths.Under(data) : AppPaths.Default;
        var (settings, problem) = RecorderSettings.Load(paths);
        // The checks create Core Audio and UI Automation objects, which mustn't be made on this (STA) thread.
        var results = Task.Run(() => SelfCheck.Run(paths, settings)).GetAwaiter().GetResult();
        string heading = $"TrackTap {Version} self-check, {DateTime.Now:yyyy-MM-dd HH:mm:ss}\n" +
                         $"Running from {Setup.ExePath} ({(Setup.IsPublishedBuild ? "published build" : "development build")})" +
                         (problem is null ? "" : $"\n{problem}");
        try
        {
            string full = Path.GetFullPath(reportPath);
            Directory.CreateDirectory(Path.GetDirectoryName(full)!);
            File.WriteAllText(full, SelfCheck.Report(results, heading));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return 2;
        }
        return results.All(r => r.Passed) ? 0 : 1;
    }

    private bool TryRepairStartWithWindows(Installation installation)
    {
        try
        {
            return installation.RepairStartWithWindows(Setup.ExePath);
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or System.Security.SecurityException or IOException)
        {
            _log?.Write($"Couldn't check Start with Windows: {ex.Message}");
            return false;
        }
    }

    private void OnPowerModeChanged(object? sender, PowerModeChangedEventArgs e)
    {
        if (e.Mode is PowerModes.Suspend or PowerModes.Resume) _model?.OnPowerChanged(resumed: e.Mode == PowerModes.Resume);
    }

    /// <summary>Stops any recording (after asking, if <paramref name="confirm"/>), waits for its songs, and exits.</summary>
    public async Task ExitAsync(bool confirm)
    {
        if (_exiting || _model is null) return;
        if (confirm && _model.IsRunning)
        {
            ShowMainWindow();
            var answer = MessageBox.Show(_window!, "A recording is running. Stop it, save its songs and exit?", "Exit TrackTap",
                MessageBoxButton.OKCancel, MessageBoxImage.Question, MessageBoxResult.Cancel);
            if (answer != MessageBoxResult.OK) return;
        }
        _exiting = true;
        // A recording still starting can't be stopped yet; wait until it has started, then stop it properly.
        while (_model.State == RunState.Starting) await Task.Delay(100);
        await _model.StopAsync("the app is exiting");
        SystemEvents.PowerModeChanged -= OnPowerModeChanged;
        _log?.Write("Exiting");
        _settingsWindow?.Close();
        _checklistWindow?.Close();
        _window?.Close();
        _tray?.Dispose();
        _instance?.Dispose();
        _log?.Dispose();
        Shutdown(0);
    }

    private void OnMainWindowClosing(object? sender, CancelEventArgs e)
    {
        if (_exiting) return;
        // Closing the window hides it; the app keeps running (and recording) in the tray.
        e.Cancel = true;
        _window!.Hide();
        if (_toldAboutTray) return;
        _toldAboutTray = true;
        Notify("TrackTap is still running",
            _model!.IsRunning ? "It keeps recording in the tray. Right-click the icon to stop or exit." : "It stays in the tray. Right-click the icon to exit.",
            warning: false);
    }

    private void OnDispatcherUnhandledException(object sender, DispatcherUnhandledExceptionEventArgs e)
    {
        _log?.Write($"Unhandled error on the UI thread: {e.Exception}");
        ShowMessage("Something went wrong", $"{e.Exception.Message}\n\nThe details are in the log.", warning: true);
        e.Handled = true;
    }

    private void TrySave(RecorderSettings settings, AppPaths paths)
    {
        try
        {
            settings.Save(paths);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _log?.Write($"Couldn't write the settings file: {ex.Message}");
        }
    }

    public bool IsMainWindowVisible => _window is { IsVisible: true, WindowState: not WindowState.Minimized };

    public void ShowMainWindow()
    {
        if (_window is null || _exiting) return;
        _window.Show();
        if (_window.WindowState == WindowState.Minimized) _window.WindowState = WindowState.Normal;
        _window.Activate();
    }

    public void ShowSettings()
    {
        if (_model is null) return;
        if (_settingsWindow is not null)
        {
            _settingsWindow.Activate();
            return;
        }
        bool? startsWithWindows = _installation is null ? null : _installation.StartWithWindowsCommand is not null;
        var model = new SettingsViewModel(_model.Settings, recording: _model.IsRunning, startsWithWindows);
        _settingsWindow = new SettingsWindow(model, edited =>
        {
            try
            {
                _model.ApplySettings(edited.Build());
                if (_installation is not null && edited.StartWithWindows is { } on && on != startsWithWindows)
                {
                    _installation.SetStartWithWindows(on, Setup.ExePath);
                    _log?.Write(on ? $"Start with Windows on: {Installation.StartCommand(Setup.ExePath)}" : "Start with Windows off");
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException)
            {
                ShowMessage("Couldn't save the settings", ex.Message, warning: true);
            }
        });
        Place(_settingsWindow);
        _settingsWindow.Closed += (_, _) => _settingsWindow = null;
        _settingsWindow.Show();
    }

    public void ShowChecklist(bool startAfter)
    {
        if (_model is null) return;
        if (_checklistWindow is not null)
        {
            _checklistWindow.Activate();
            return;
        }
        var model = new ChecklistViewModel(startAfter, _model.Settings.TargetApp, _model.Settings.TargetName, log: _log);
        _checklistWindow = new ChecklistWindow(model, startAfter ? () =>
        {
            _model.MarkChecklistDone(true);
            _ = _model.StartAsync();
        } : null);
        Place(_checklistWindow);
        _checklistWindow.Closed += (_, _) => _checklistWindow = null;
        _checklistWindow.Show();
    }

    public void Notify(string title, string text, bool warning) => _tray?.Notify(title, text, warning);

    public void ShowMessage(string title, string text, bool warning)
    {
        var image = warning ? MessageBoxImage.Warning : MessageBoxImage.Information;
        if (IsMainWindowVisible) MessageBox.Show(_window!, text, title, MessageBoxButton.OK, image);
        else MessageBox.Show(text, title, MessageBoxButton.OK, image);
    }

    public bool Confirm(string title, string text)
    {
        var result = IsMainWindowVisible
            ? MessageBox.Show(_window!, text, title, MessageBoxButton.OKCancel, MessageBoxImage.Question, MessageBoxResult.Cancel)
            : MessageBox.Show(text, title, MessageBoxButton.OKCancel, MessageBoxImage.Question, MessageBoxResult.Cancel);
        return result == MessageBoxResult.OK;
    }

    public nint MainWindowHandle => _window is null ? 0 : new WindowInteropHelper(_window).Handle;

    /// <summary>Over the main window when it is showing, otherwise in the middle of the screen.</summary>
    private void Place(Window window)
    {
        if (IsMainWindowVisible)
        {
            window.Owner = _window;
            window.WindowStartupLocation = WindowStartupLocation.CenterOwner;
        }
        else
        {
            window.WindowStartupLocation = WindowStartupLocation.CenterScreen;
        }
    }
}
