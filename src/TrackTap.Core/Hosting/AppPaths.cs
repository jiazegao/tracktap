namespace TrackTap.Core.Hosting;

/// <summary>Where the app keeps its files.</summary>
/// <param name="RoamingDirectory">Small files that follow the user: settings.json.</param>
/// <param name="LocalDirectory">Large or machine-specific files: logs, recording sessions and the lookup cache.</param>
/// <param name="DefaultLibraryDirectory">Where the MP3s go unless the settings say otherwise.</param>
public sealed record AppPaths(string RoamingDirectory, string LocalDirectory, string DefaultLibraryDirectory)
{
    public const string AppName = "TrackTap";

    /// <summary>%AppData%\TrackTap, %LocalAppData%\TrackTap, and Music\TrackTap for the library.</summary>
    public static AppPaths Default { get; } = new(
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), AppName),
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), AppName),
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyMusic), AppName));

    /// <summary>Everything under one folder: for tests, or a copy that leaves no trace elsewhere.</summary>
    public static AppPaths Under(string directory)
    {
        string root = Path.GetFullPath(directory);
        return new AppPaths(Path.Combine(root, "settings"), Path.Combine(root, "data"), Path.Combine(root, "library"));
    }

    public string SettingsFile => Path.Combine(RoamingDirectory, "settings.json");

    public string LogDirectory => Path.Combine(LocalDirectory, "logs");

    public string DefaultSessionsDirectory => Path.Combine(LocalDirectory, "sessions");

    public string LookupCacheDirectory => Path.Combine(LocalDirectory, "lookup-cache");
}
