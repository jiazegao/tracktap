namespace TrackTap.App;

/// <summary>The command line (docs/architecture.md, "Single instance and signals" and "Packaging").</summary>
/// <param name="Minimized">Start in the tray, without showing the window.</param>
/// <param name="Start">Start recording at once (the checklist still comes first if it hasn't been done).</param>
/// <param name="Exit">Ask the running copy to finish saving and exit, then exit.</param>
/// <param name="DataDirectory">Keep settings, logs, recordings and the library under this folder.</param>
/// <param name="Snapshot">Render each window with sample data to PNG files in this folder, then exit.</param>
/// <param name="Check">Run the self-check, write its report to this file, and exit with 0 if it passed.</param>
/// <param name="Install">Install this build for the current user without asking, then start the installed copy.</param>
/// <param name="Uninstall">Uninstall (what Settings › Apps runs).</param>
/// <param name="Quiet">With --install or --uninstall: no questions or messages.</param>
public sealed record StartupOptions(
    bool Minimized, bool Start, bool Exit, string? DataDirectory, string? Snapshot,
    string? Check = null, bool Install = false, bool Uninstall = false, bool Quiet = false)
{
    /// <summary>Started with no options: the only launch that may offer to install.</summary>
    public bool Plain => !Minimized && !Start && !Exit && DataDirectory is null && Snapshot is null && Check is null && !Install && !Uninstall;

    public static StartupOptions Parse(IReadOnlyList<string> args)
    {
        bool minimized = false, start = false, exit = false, install = false, uninstall = false, quiet = false;
        string? data = null, snapshot = null, check = null;
        for (int i = 0; i < args.Count; i++)
        {
            switch (args[i].ToLowerInvariant())
            {
                case "--minimized":
                    minimized = true;
                    break;
                case "--start":
                    start = true;
                    break;
                case "--exit":
                    exit = true;
                    break;
                case "--data-dir" when i + 1 < args.Count:
                    data = args[++i];
                    break;
                case "--snapshot" when i + 1 < args.Count:
                    snapshot = args[++i];
                    break;
                case "--check" when i + 1 < args.Count:
                    check = args[++i];
                    break;
                case "--install":
                    install = true;
                    break;
                case "--uninstall":
                    uninstall = true;
                    break;
                case "--quiet":
                    quiet = true;
                    break;
            }
        }
        return new StartupOptions(minimized, start, exit, data, snapshot, check, install, uninstall, quiet);
    }
}
