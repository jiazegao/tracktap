using System.IO;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using TrackTap.Core.Hosting;
using TrackTap.Core.Locator;

namespace TrackTap.App;

/// <summary>
/// --snapshot: renders each window, filled with sample data, to a PNG (docs/architecture.md, "Tests"). The windows are
/// shown off-screen, outside the taskbar, so the layout can be checked without anyone at the screen. Nothing is
/// recorded and no settings are written.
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
        oneFolder.FileNameTemplate = TrackTap.Core.Library.PathTemplate.FlatLibrary;
        Render(new SettingsWindow(new SettingsViewModel(oneFolder, recording: false)) { Height = 1250 }, Path.Combine(folder, "settings-one-folder.png"));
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
        return 0;
    }

    private static void Render(Window window, string path, Action<Window>? prepare = null)
    {
        window.ShowInTaskbar = false;
        window.ShowActivated = false;
        window.WindowStartupLocation = WindowStartupLocation.Manual;
        window.Left = -30000;
        window.Top = -30000;
        window.Show();
        // Let layout, data binding and rendering settle.
        window.Dispatcher.Invoke(() => { }, DispatcherPriority.ApplicationIdle);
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
