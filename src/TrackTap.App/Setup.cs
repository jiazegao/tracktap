using System.Diagnostics;
using System.IO;
using System.Windows;
using TrackTap.Core.Hosting;

namespace TrackTap.App;

/// <summary>
/// Installing, updating and uninstalling from the app itself (docs/architecture.md, "Install, update, uninstall"). The work
/// is <see cref="Installation"/>'s; this adds the questions, and closes a running copy first.
/// </summary>
internal static class Setup
{
    private static readonly TimeSpan CloseTimeout = TimeSpan.FromSeconds(60);

    /// <summary>A published build: one TrackTap.exe with no TrackTap.dll beside it, which a dev build has.</summary>
    public static bool IsPublishedBuild => !File.Exists(Path.Combine(AppContext.BaseDirectory, "TrackTap.dll"));

    public static string ExePath => Environment.ProcessPath ?? Path.Combine(AppContext.BaseDirectory, InstallLocations.ExeName);

    public static Version CurrentVersion =>
        typeof(Setup).Assembly.GetName().Version is { } v ? new Version(v.Major, v.Minor, Math.Max(0, v.Build)) : new Version(0, 0, 0);

    /// <summary>
    /// Whether to offer to install: a published build, started without options, from outside the program folder,
    /// with nothing as new installed.
    /// </summary>
    public static bool ShouldOffer(StartupOptions options, Installation installation)
    {
        if (!options.Plain || !IsPublishedBuild || installation.IsInstalledExe(ExePath)) return false;
        return installation.Installed()?.ParsedVersion is not { } installed || installed < CurrentVersion;
    }

    /// <summary>Installs or updates this build, asking first if <paramref name="ask"/>, and starts the installed copy.</summary>
    /// <returns>True if the installed copy was started, so this one should exit.</returns>
    public static bool Install(Installation installation, bool ask, bool quiet)
    {
        var installed = installation.Installed();
        string version = App.Version;
        string title = installed is null ? "Install TrackTap" : "Update TrackTap";
        if (ask)
        {
            string text = installed is null
                ? $"Install TrackTap {version} for your Windows account?\n\n" +
                  $"It goes in {installation.Locations.ProgramDirectory}, gets a Start menu entry, and can be uninstalled from Settings › Apps. " +
                  "It needs no administrator rights.\n\nChoose No to run it from here without installing it."
                : $"Update the installed TrackTap {installed.Version} to {version}?\n\n" +
                  "If TrackTap is running, it is closed first: a recording stops and its songs are saved.\n\n" +
                  "Choose No to run this copy without installing it.";
            if (MessageBox.Show(text, title, MessageBoxButton.YesNo, MessageBoxImage.Question, MessageBoxResult.Yes) != MessageBoxResult.Yes) return false;
        }
        if (!CloseRunningCopy())
        {
            if (!quiet)
                MessageBox.Show("TrackTap is still running and didn't close within a minute, so nothing was installed. Exit it from its tray icon and try again.",
                    title, MessageBoxButton.OK, MessageBoxImage.Warning);
            return false;
        }
        try
        {
            installation.Install(AppContext.BaseDirectory, version);
            Process.Start(new ProcessStartInfo(installation.Locations.ExePath) { UseShellExecute = false, WorkingDirectory = installation.Locations.ProgramDirectory })?.Dispose();
            return true;
        }
        catch (Exception ex)
        {
            if (!quiet) MessageBox.Show($"Installing failed: {ex.Message}", title, MessageBoxButton.OK, MessageBoxImage.Warning);
            return false;
        }
    }

    /// <summary>Uninstalls, after asking unless <paramref name="quiet"/>. Songs, recordings and settings are kept.</summary>
    /// <returns>The exit code: 0 if uninstalled.</returns>
    public static int Uninstall(Installation installation, bool quiet)
    {
        const string title = "Uninstall TrackTap";
        if (!quiet && MessageBox.Show("Uninstall TrackTap?\n\nYour songs, recordings and settings are kept.", title,
                MessageBoxButton.YesNo, MessageBoxImage.Question, MessageBoxResult.No) != MessageBoxResult.Yes)
            return 1;
        if (!CloseRunningCopy())
        {
            if (!quiet)
                MessageBox.Show("TrackTap is still running and didn't close within a minute, so it wasn't uninstalled. Exit it from its tray icon and try again.",
                    title, MessageBoxButton.OK, MessageBoxImage.Warning);
            return 1;
        }
        bool deleteLater;
        try
        {
            deleteLater = installation.Uninstall(ExePath);
        }
        catch (Exception ex)
        {
            if (!quiet) MessageBox.Show($"Uninstalling failed: {ex.Message}", title, MessageBoxButton.OK, MessageBoxImage.Warning);
            return 1;
        }
        // This exe is in the program folder, so its files go once this process has exited.
        if (deleteLater) installation.DeleteAfterExit(Environment.ProcessId)?.Dispose();
        if (!quiet)
        {
            var paths = AppPaths.Default;
            var (settings, _) = RecorderSettings.Load(paths);
            // Songs can be in the library folder and in the folder set for "All in one folder".
            string oneFolder = settings.OneFolderPath.Trim();
            string songs = oneFolder.Length == 0 || oneFolder.Equals(settings.LibraryFolder, StringComparison.OrdinalIgnoreCase)
                ? settings.LibraryFolder
                : $"{settings.LibraryFolder} and {oneFolder}";
            MessageBox.Show("TrackTap was uninstalled. These are kept, in case you want them:\n\n" +
                            $"• your songs, in {songs}\n" +
                            $"• the settings, in {paths.RoamingDirectory}\n" +
                            $"• recordings, logs and the lookup cache, in {paths.LocalDirectory}\n\n" +
                            "Delete those folders if you don't need them.",
                "TrackTap uninstalled", MessageBoxButton.OK, MessageBoxImage.Information);
        }
        return 0;
    }

    /// <summary>
    /// Asks a running copy to exit (it stops any recording and saves its songs first) and waits up to a minute.
    /// True once none is running.
    /// </summary>
    private static bool CloseRunningCopy()
    {
        if (!SingleInstance.IsRunning(null)) return true;
        SingleInstance.Signal(null, exit: true);
        var watch = Stopwatch.StartNew();
        while (watch.Elapsed < CloseTimeout)
        {
            Thread.Sleep(250);
            if (!SingleInstance.IsRunning(null)) return true;
        }
        return false;
    }
}
