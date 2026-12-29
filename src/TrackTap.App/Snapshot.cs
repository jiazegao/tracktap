using System.IO;
using System.Windows;
using System.Windows.Automation.Peers;
using System.Windows.Automation.Provider;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using TrackTap.Core.Hosting;
using TrackTap.Core.Locator;

namespace TrackTap.App;

/// <summary>
/// --snapshot: renders each window, filled with sample data, to a PNG (docs/architecture.md, "Tests"), then presses
/// each window's closing buttons and the song list's Delete, and writes whether they worked to checks.txt. The windows
/// are shown off-screen, outside the taskbar, so the layout and the buttons can be checked without anyone at the
/// screen. Nothing is recorded, deleted or saved. The exit code is 1 if a check failed.
/// </summary>
internal static class Snapshot
{
    public static int Run(string folder)
    {
        Directory.CreateDirectory(folder);
        string scratch = Path.Combine(Path.GetTempPath(), "tracktap-snapshot");
        var paths = AppPaths.Under(scratch);
        var settings = RecorderSettings.Defaults(paths);
        using var log = new FileLog(Path.Combine(scratch, "logs"));

        var main = new MainViewModel(paths, settings, log, Dispatcher.CurrentDispatcher);
        main.LoadDemo(DemoCover());
        Render(new MainWindow { DataContext = main }, Path.Combine(folder, "main.png"));

        // Windows caps a window's height at the screen's, so the bottom of the settings is rendered scrolled down.
        Render(new SettingsWindow(new SettingsViewModel(settings, recording: true, startWithWindows: true)) { Height = 1250 }, Path.Combine(folder, "settings.png"));
        Render(new SettingsWindow(new SettingsViewModel(settings, recording: false, startWithWindows: true)), Path.Combine(folder, "settings-bottom.png"),
            window => ((SettingsWindow)window).Scroller.ScrollToEnd());
        var oneFolder = settings.Clone();
        oneFolder.Bitrate = 160;
        oneFolder.QuieterDb = 6;
        oneFolder.FileNameTemplate = TrackTap.Core.Library.PathTemplate.FlatLibrary;
        Render(new SettingsWindow(new SettingsViewModel(oneFolder, recording: false)) { Height = 1250 }, Path.Combine(folder, "settings-one-folder.png"));
        var oneFolderElsewhere = oneFolder.Clone();
        oneFolderElsewhere.OneFolderPath = @"D:\Songs";
        Render(new SettingsWindow(new SettingsViewModel(oneFolderElsewhere, recording: false)) { Height = 1250 }, Path.Combine(folder, "settings-one-folder-path.png"));
        var template = settings.Clone();
        template.FileNameTemplate = @"{artist}\{year} - {album}\{track:00} {title}";
        Render(new SettingsWindow(new SettingsViewModel(template, recording: false)) { Height = 1250 }, Path.Combine(folder, "settings-template.png"));

        var checklist = new ChecklistViewModel(startAfter: true, "HarborPlayer.exe", "Harbor Player", measure: false);
        checklist.Apply(new ChecklistMeasurement(true, new AudioSessionInfo(25880, "Speakers (Realtek Audio)", SessionActivity.Active, 1f, false, 0.3f,
            new DeviceFormat(96000, 2, 24))));
        Render(new ChecklistWindow(checklist), Path.Combine(folder, "checklist.png"));

        var first = new MainViewModel(paths, settings, log, Dispatcher.CurrentDispatcher);
        Render(new MainWindow { DataContext = first }, Path.Combine(folder, "main-first-run.png"));

        var idle = new MainViewModel(paths, settings, log, Dispatcher.CurrentDispatcher);
        idle.LoadDemoIdle();
        Render(new MainWindow { DataContext = idle }, Path.Combine(folder, "main-idle.png"));

        var interrupted = new MainViewModel(paths, settings, log, Dispatcher.CurrentDispatcher);
        interrupted.LoadDemoRecovery();
        Render(new MainWindow { DataContext = interrupted }, Path.Combine(folder, "main-interrupted.png"));

        var checks = CheckButtons(settings);
        var menuModel = new MainViewModel(paths, settings, log, Dispatcher.CurrentDispatcher);
        menuModel.LoadDemo(DemoCover());
        checks.AddRange(CheckSongMenu(menuModel));
        File.WriteAllLines(Path.Combine(folder, "checks.txt"), checks.Select(c => $"{(c.Passed ? "pass" : "FAIL")}  {c.What}"));
        return checks.All(c => c.Passed) ? 0 : 1;
    }

    /// <summary>
    /// Presses the buttons that should close the checklist and the settings, as a click would. A layout can't show
    /// whether a button does anything, and these windows aren't dialogs, so nothing closes them for free.
    /// </summary>
    private static List<(string What, bool Passed)> CheckButtons(RecorderSettings settings)
    {
        var checks = new List<(string, bool)>();
        ChecklistViewModel Checklist(bool startAfter) => new(startAfter, "HarborPlayer.exe", "Harbor Player", measure: false);

        checks.Add(("The checklist's Close button closes it", Closes(new ChecklistWindow(Checklist(startAfter: false)), "Close")));

        bool started = false;
        bool closed = Closes(new ChecklistWindow(Checklist(startAfter: true), () => started = true), "Start recording");
        checks.Add(("The checklist's Start recording button closes it and starts", closed && started));

        bool saved = false;
        closed = Closes(new SettingsWindow(new SettingsViewModel(settings, recording: false), _ => saved = true), "Cancel");
        checks.Add(("The settings' Cancel button closes them without saving", closed && !saved));

        closed = Closes(new SettingsWindow(new SettingsViewModel(settings, recording: false), _ => saved = true), "Save");
        checks.Add(("The settings' Save button saves and closes them", closed && saved));
        return checks;
    }

    /// <summary>
    /// Checks the song list's right-click menu without opening it: the menu is pointed at the list, as a right-click
    /// does, and its Delete item is pressed the way a click does. The sample songs' files don't exist, so Delete only
    /// takes the row off the list and nothing on the disk is touched; with no shell to ask, a song whose file did exist
    /// would be left alone.
    /// </summary>
    private static List<(string What, bool Passed)> CheckSongMenu(MainViewModel model)
    {
        var checks = new List<(string, bool)>();
        var window = new MainWindow { DataContext = model };
        ShowOffScreen(window);
        try
        {
            var list = window.SongList;
            var menu = list.ContextMenu;
            menu.PlacementTarget = list;
            var headers = menu.Items.OfType<MenuItem>().Select(m => m.Header as string).ToList();
            checks.Add(("The song menu has Play, Show in folder and Delete", headers.SequenceEqual(["Play", "Show in folder", "Delete"])));
            var delete = menu.Items.OfType<MenuItem>().First(m => m.Header as string == "Delete");

            var notKept = model.Songs.First(s => !s.CanOpen);
            list.SelectedItem = notKept;
            window.Dispatcher.Invoke(() => { }, DispatcherPriority.ApplicationIdle);
            checks.Add(("Delete is off for a song with no file", !delete.IsEnabled));

            var withFile = model.Songs.First(s => s.CanOpen);
            list.SelectedItem = withFile;
            window.Dispatcher.Invoke(() => { }, DispatcherPriority.ApplicationIdle);
            bool gone = false;
            if (delete.IsEnabled && !File.Exists(withFile.Path))
            {
                int before = model.Songs.Count;
                ((IInvokeProvider)new MenuItemAutomationPeer(delete).GetPattern(PatternInterface.Invoke)).Invoke();
                window.Dispatcher.Invoke(() => { }, DispatcherPriority.ApplicationIdle);
                gone = model.Songs.Count == before - 1 && !model.Songs.Contains(withFile);
            }
            checks.Add(("Delete takes a song whose file is gone off the list", gone));
        }
        finally
        {
            window.Close();
        }
        return checks;
    }

    /// <summary>Shows a window off-screen, presses the button with the given text the way a click does, and says whether the window closed.</summary>
    private static bool Closes(Window window, string buttonText)
    {
        bool closed = false;
        window.Closed += (_, _) => closed = true;
        ShowOffScreen(window);
        try
        {
            if (FindButton(window, buttonText) is not { IsEnabled: true } button) return false;
            // The automation peer's Invoke runs the button's own click path, including what IsDefault and IsCancel do.
            ((IInvokeProvider)new ButtonAutomationPeer(button).GetPattern(PatternInterface.Invoke)).Invoke();
            window.Dispatcher.Invoke(() => { }, DispatcherPriority.ApplicationIdle);
            return closed;
        }
        finally
        {
            if (!closed) window.Close();
        }
    }

    private static Button? FindButton(DependencyObject root, string text)
    {
        for (int i = 0, n = VisualTreeHelper.GetChildrenCount(root); i < n; i++)
        {
            var child = VisualTreeHelper.GetChild(root, i);
            if (child is Button { Content: string content } button && content == text) return button;
            if (FindButton(child, text) is { } found) return found;
        }
        return null;
    }

    private static void ShowOffScreen(Window window)
    {
        window.ShowInTaskbar = false;
        window.ShowActivated = false;
        window.WindowStartupLocation = WindowStartupLocation.Manual;
        window.Left = -30000;
        window.Top = -30000;
        window.Show();
        // Let layout, data binding and rendering settle.
        window.Dispatcher.Invoke(() => { }, DispatcherPriority.ApplicationIdle);
    }

    private static void Render(Window window, string path, Action<Window>? prepare = null)
    {
        ShowOffScreen(window);
        if (prepare is not null)
        {
            prepare(window);
            window.Dispatcher.Invoke(() => { }, DispatcherPriority.ApplicationIdle);
        }
        var root = (FrameworkElement)VisualTreeHelper.GetChild(window, 0);
        int width = (int)Math.Ceiling(root.ActualWidth), height = (int)Math.Ceiling(root.ActualHeight);
        var visual = new DrawingVisual();
        using (var dc = visual.RenderOpen())
        {
            // The window may be drawn on a system backdrop that a bitmap can't capture, so put a plain background under it.
            dc.DrawRectangle(Background(window), null, new Rect(0, 0, width, height));
            dc.DrawRectangle(new VisualBrush(root), null, new Rect(0, 0, width, height));
        }
        var bitmap = new RenderTargetBitmap(width, height, 96, 96, PixelFormats.Pbgra32);
        bitmap.Render(visual);
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(bitmap));
        using (var file = File.Create(path)) encoder.Save(file);
        window.Close();
    }

    /// <summary>The window's background if it is solid; otherwise dark or light to suit its text colour.</summary>
    private static Brush Background(Window window)
    {
        if (window.Background is SolidColorBrush { Color.A: 255 } solid) return solid;
        var text = (window.Foreground as SolidColorBrush)?.Color ?? Colors.Black;
        bool darkText = 0.299 * text.R + 0.587 * text.G + 0.114 * text.B < 128;
        return new SolidColorBrush(darkText ? Color.FromRgb(0xF3, 0xF3, 0xF3) : Color.FromRgb(0x20, 0x20, 0x20));
    }

    /// <summary>A stand-in cover: a diagonal gradient.</summary>
    private static ImageSource DemoCover()
    {
        const int size = 192;
        var pixels = new byte[size * size * 4];
        for (int y = 0; y < size; y++)
        {
            for (int x = 0; x < size; x++)
            {
                int i = (y * size + x) * 4;
                pixels[i] = (byte)(120 + x / 2);
                pixels[i + 1] = (byte)(60 + y / 3);
                pixels[i + 2] = (byte)(200 - (x + y) / 4);
                pixels[i + 3] = 255;
            }
        }
        var image = BitmapSource.Create(size, size, 96, 96, PixelFormats.Bgra32, null, pixels, size * 4);
        image.Freeze();
        return image;
    }
}
