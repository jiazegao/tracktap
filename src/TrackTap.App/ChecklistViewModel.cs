using System.Collections.ObjectModel;
using System.Windows.Media;
using System.Windows.Threading;
using TrackTap.Core.Hosting;
using TrackTap.Core.Locator;

namespace TrackTap.App;

/// <summary>One row of the checklist window.</summary>
public sealed class ChecklistRow(ChecklistItem item) : ObservableObject
{
    private CheckState _state = item.InfoOnly ? CheckState.Info : CheckState.Unknown;
    private string _measured = item.Measured ? "Checking…" : "";

    public ChecklistItem Item { get; } = item;

    public string Name => Item.Name;

    public string Setting => Item.InfoOnly ? Item.Setting : $"Set to: {Item.Setting}";

    public string Why => Item.Why;

    public bool Measured => Item.Measured;

    /// <summary>What the app sees now, for a measured item.</summary>
    public string MeasuredText { get => _measured; private set => Set(ref _measured, value); }

    public CheckState State
    {
        get => _state;
        private set
        {
            if (!Set(ref _state, value)) return;
            OnPropertyChanged(nameof(Glyph));
            OnPropertyChanged(nameof(GlyphBrush));
        }
    }

    /// <summary>✓ measured and right, ! needs changing, ? can't be measured now or is yours to check, i information.</summary>
    public string Glyph => _state switch
    {
        CheckState.Ok => "✓",
        CheckState.Warning => "!",
        CheckState.Info => "i",
        _ => Item.Measured ? "?" : "•",
    };

    public Brush GlyphBrush => _state switch
    {
        CheckState.Ok => Brushes.SeaGreen,
        CheckState.Warning => Brushes.DarkOrange,
        _ => Brushes.Gray,
    };

    public void Show((CheckState State, string Text) verdict)
    {
        State = verdict.State;
        MeasuredText = verdict.Text;
    }
}

/// <summary>
/// The pre-flight checklist (docs/architecture.md, "Checklist"). The chosen app's mixer volume and output format are
/// measured every 2 s on the thread pool, never on the UI thread (Core Audio).
/// </summary>
public sealed class ChecklistViewModel : ObservableObject, IDisposable
{
    private readonly DispatcherTimer? _timer;
    private readonly string _targetName;
    private readonly SystemTargetScanner _scanner;
    private readonly RetryLog _measureLog;
    private bool _measuring;
    private bool _disposed;

    /// <param name="targetApp">The chosen app's executable, or "" when none is chosen yet.</param>
    /// <param name="targetName">Its name for people.</param>
    /// <param name="log">Where a measurement that fails is noted.</param>
    public ChecklistViewModel(bool startAfter, string targetApp, string targetName, bool measure = true, FileLog? log = null)
    {
        StartAfter = startAfter;
        targetApp = targetApp.Trim();
        _targetName = targetApp.Length == 0 ? "" : targetName;
        _scanner = new SystemTargetScanner(targetApp);
        _measureLog = new RetryLog(log, "Measuring for the checklist");
        foreach (var item in Checklist.Items) Rows.Add(new ChecklistRow(item));
        if (targetApp.Length == 0) Apply(new ChecklistMeasurement(false, null));
        if (!measure || targetApp.Length == 0) return;
        _timer = new DispatcherTimer(TimeSpan.FromSeconds(2), DispatcherPriority.Background, (_, _) => _ = MeasureAsync(), Dispatcher.CurrentDispatcher);
        _timer.Start();
        _ = MeasureAsync();
    }

    public ObservableCollection<ChecklistRow> Rows { get; } = [];

    /// <summary>Opened by Start before the first recording: offer to start from here.</summary>
    public bool StartAfter { get; }

    public void Apply(ChecklistMeasurement measurement)
    {
        foreach (var row in Rows)
        {
            if (row.Item.Name == Checklist.MixerVolume) row.Show(Checklist.MixerVerdict(measurement, _targetName));
            else if (row.Item.Name == Checklist.DeviceFormat) row.Show(Checklist.DeviceVerdict(measurement, _targetName));
        }
    }

    private async Task MeasureAsync()
    {
        if (_measuring || _disposed) return;
        _measuring = true;
        try
        {
            var measurement = await Task.Run(() => Checklist.Measure(_scanner));
            if (!_disposed) Apply(measurement);
            _measureLog.Worked();
        }
        catch (Exception ex)
        {
            // Nothing awaits a measurement, so nothing may escape it. The next tick tries again.
            _measureLog.Failed(ex);
        }
        finally
        {
            _measuring = false;
        }
    }

    public void Dispose()
    {
        _disposed = true;
        _timer?.Stop();
    }
}
