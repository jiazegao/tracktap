using System.ComponentModel;
using Forms = System.Windows.Forms;

namespace TrackTap.App;

/// <summary>
/// The tray icon (docs/architecture.md, "What the user sees"): its colour shows the state, its menu starts and stops
/// recording and opens the windows, and its balloons carry the few notifications. Windows Forms' NotifyIcon, which
/// needs no extra package; its events arrive on the UI thread, whose message loop WPF runs.
/// </summary>
public sealed class TrayIcon : IDisposable
{
    private readonly MainViewModel _model;
    private readonly Forms.NotifyIcon _icon;
    private readonly Forms.ToolStripMenuItem _startStop;

    public TrayIcon(MainViewModel model, Action showWindow, Action openSettings, Action openChecklist, Action exit)
    {
        _model = model;
        _startStop = new Forms.ToolStripMenuItem(model.StartStopText, null, (_, _) => model.StartStop());
        var menu = new Forms.ContextMenuStrip();
        menu.Items.Add(_startStop);
        menu.Items.Add(new Forms.ToolStripSeparator());
        menu.Items.Add(new Forms.ToolStripMenuItem("Show window", null, (_, _) => showWindow()) { Font = new System.Drawing.Font(menu.Font, System.Drawing.FontStyle.Bold) });
        menu.Items.Add(new Forms.ToolStripMenuItem("Open library folder", null, (_, _) => model.OpenLibraryCommand.Execute(null)));
        menu.Items.Add(new Forms.ToolStripMenuItem("Settings…", null, (_, _) => openSettings()));
        menu.Items.Add(new Forms.ToolStripMenuItem("Checklist…", null, (_, _) => openChecklist()));
        menu.Items.Add(new Forms.ToolStripSeparator());
        menu.Items.Add(new Forms.ToolStripMenuItem("Exit", null, (_, _) => exit()));
        menu.Opening += (_, _) =>
        {
            _startStop.Text = model.StartStopText;
            _startStop.Enabled = model.StartStopCommand.CanExecute(null);
        };

        _icon = new Forms.NotifyIcon { ContextMenuStrip = menu, Visible = true };
        _icon.DoubleClick += (_, _) => showWindow();
        _icon.BalloonTipClicked += (_, _) => showWindow();
        Update();
        model.PropertyChanged += OnModelChanged;
    }

    /// <summary>A balloon, which Windows 11 shows as a notification.</summary>
    public void Notify(string title, string text, bool warning) =>
        _icon.ShowBalloonTip(8000, title, text, warning ? Forms.ToolTipIcon.Warning : Forms.ToolTipIcon.Info);

    private void OnModelChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(MainViewModel.IconState) or nameof(MainViewModel.StatusText) or nameof(MainViewModel.NowTitle) or nameof(MainViewModel.SongsText))
            Update();
    }

    private void Update()
    {
        _icon.Icon = AppIcons.Tray(_model.IconState);
        string text = $"TrackTap: {_model.StatusText}";
        if (_model.NowTitle.Length > 0 && _model.IsRunning) text += $"\n{_model.NowTitle}";
        if (_model.SongsText.Length > 0) text += $"\n{_model.SongsText}";
        // NotifyIcon refuses tooltips over 127 characters.
        _icon.Text = text.Length <= 127 ? text : text[..126] + "…";
    }

    public void Dispose()
    {
        _model.PropertyChanged -= OnModelChanged;
        _icon.Visible = false;
        _icon.ContextMenuStrip?.Dispose();
        _icon.Dispose();
    }
}
