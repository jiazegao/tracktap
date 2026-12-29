using System.Text.Json;
using System.Text.Json.Serialization;
using TrackTap.Core.Library;
using TrackTap.Core.Metadata;
using TrackTap.Core.Monitoring;
using TrackTap.Core.Mp3;

namespace TrackTap.Core.Hosting;

/// <summary>
/// The app's settings (docs/architecture.md, "Settings"), kept in settings.json. Changes apply to the next recording.
/// Missing fields take their defaults, so an older file still loads.
/// </summary>
public sealed class RecorderSettings
{
    public const int CurrentVersion = 1;

    private static readonly JsonSerializerOptions Json = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
        Converters = { new JsonStringEnumConverter(JsonNamingPolicy.CamelCase) },
    };

    public int Version { get; set; } = CurrentVersion;

    /// <summary>The app to record: its executable's file name, such as "Player.exe". Empty until one is chosen.</summary>
    public string TargetApp { get; set; } = "";

    /// <summary>The chosen app's name for people, as it was when it was chosen.</summary>
    public string TargetAppName { get; set; } = "";

    /// <summary>
    /// Where track names come from: "auto" (the recorded app's own session in Windows' media controls), "none", or
    /// one media session's app ID.
    /// </summary>
    public string TrackNames { get; set; } = MediaSessionMatcher.Auto;

    /// <summary>The music library the MP3s go to.</summary>
    public string LibraryFolder { get; set; } = "";

    public Mp3Mode Encoding { get; set; } = Mp3Mode.ConstantBitrate;

    /// <summary>For constant bitrate, in kbps.</summary>
    public int Bitrate { get; set; } = 128;

    /// <summary>For VBR: LAME's -V, 0 (best) to 9.</summary>
    public int VbrQuality { get; set; } = 5;

    /// <summary>How much quieter than the recording the songs are saved, in whole dB from 0 to 12; 0 keeps the recorded level.</summary>
    public int QuieterDb { get; set; }

    public string FileNameTemplate { get; set; } = PathTemplate.DefaultLibrary;

    /// <summary>
    /// Where the songs go when they are all in one folder (<see cref="PathTemplate.FlatLibrary"/>). Empty means the
    /// library folder.
    /// </summary>
    public string OneFolderPath { get; set; } = "";

    public string IncompleteTemplate { get; set; } = PathTemplate.DefaultIncomplete;

    /// <summary>Keep songs that weren't recorded whole (in _Incomplete), or don't write them at all.</summary>
    public bool KeepIncomplete { get; set; } = true;

    /// <summary>Incomplete songs shorter than this aren't kept: the fragments left by skipping through songs.</summary>
    public double MinimumIncompleteSeconds { get; set; } = 30;

    /// <summary>Keep recordings of sound the app named no track for, as dated files.</summary>
    public bool KeepUntitled { get; set; } = true;

    /// <summary>Look up the album artist, track numbers, year and genre on Apple's iTunes Search API.</summary>
    public bool LookupEnabled { get; set; }

    /// <summary>The storefronts to search, such as "us" or "us, cn".</summary>
    public string LookupCountries { get; set; } = "";

    /// <summary>Keep a recording's raw audio after its songs are saved (needed only to cut it again).</summary>
    public bool KeepRawRecordings { get; set; }

    /// <summary>Where recordings are written while they happen (about 10.6 MB a minute).</summary>
    public string RecordingsFolder { get; set; } = "";

    /// <summary>The user has been through the pre-flight checklist; until then, Start shows it first.</summary>
    public bool ChecklistDone { get; set; }

    public static RecorderSettings Defaults(AppPaths paths) => new RecorderSettings().FillBlanks(paths);

    /// <summary>Every song goes in one folder: the file name template is the one-folder one.</summary>
    [JsonIgnore]
    public bool IsOneFolder => FileNameTemplate == PathTemplate.FlatLibrary;

    /// <summary>
    /// Where the MP3s really go: the one-folder path when that layout is chosen and a path is set, otherwise the
    /// library folder. Incomplete songs and recordings without track names go under it too.
    /// </summary>
    [JsonIgnore]
    public string SongsFolder => IsOneFolder && !string.IsNullOrWhiteSpace(OneFolderPath) ? OneFolderPath.Trim() : LibraryFolder;

    /// <summary>An app has been chosen to record.</summary>
    [JsonIgnore]
    public bool HasTarget => !string.IsNullOrWhiteSpace(TargetApp);

    /// <summary>The chosen app's name for people: the one saved with it, else its file name without ".exe".</summary>
    [JsonIgnore]
    public string TargetName => !string.IsNullOrWhiteSpace(TargetAppName) ? TargetAppName.Trim()
        : HasTarget ? Locator.SystemTargetScanner.NormalizeName(TargetApp.Trim()) : "";

    /// <summary>The encoder settings these choose.</summary>
    [JsonIgnore]
    public Mp3Settings Mp3 =>
        (Encoding == Mp3Mode.VariableBitrate ? Mp3Settings.Vbr(VbrQuality) : Mp3Settings.Cbr(Bitrate)) with { QuieterDb = QuieterDb };

    /// <summary>The lookup's storefronts as codes: "us, cn" → ["us", "cn"].</summary>
    [JsonIgnore]
    public IReadOnlyList<string> Countries =>
        LookupCountries.Split([',', ';', ' '], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(c => c.ToLowerInvariant()).ToList();

    /// <summary>Loads settings.json; a missing file gives the defaults, a damaged one is set aside as settings.json.bad.</summary>
    /// <returns>The settings, and a sentence for the user if the file couldn't be read.</returns>
    public static (RecorderSettings Settings, string? Problem) Load(AppPaths paths)
    {
        string path = paths.SettingsFile;
        if (!File.Exists(path)) return (Defaults(paths), null);
        try
        {
            var settings = JsonSerializer.Deserialize<RecorderSettings>(File.ReadAllText(path), Json) ?? new RecorderSettings();
            return (settings.FillBlanks(paths), null);
        }
        catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException or NotSupportedException)
        {
            string bad = path + ".bad";
            try
            {
                File.Copy(path, bad, overwrite: true);
            }
            catch (IOException)
            {
                // Keeping the copy is a courtesy; the defaults are used either way.
            }
            return (Defaults(paths), $"The settings file couldn't be read ({ex.Message}), so the defaults are used. The old file is kept as {bad}.");
        }
    }

    /// <summary>Saves to settings.json: written beside it first, then swapped in, so a crash can't leave half a file.</summary>
    public void Save(AppPaths paths)
    {
        Directory.CreateDirectory(paths.RoamingDirectory);
        string temp = paths.SettingsFile + ".tmp";
        File.WriteAllText(temp, JsonSerializer.Serialize(this, Json), new System.Text.UTF8Encoding(false));
        File.Move(temp, paths.SettingsFile, overwrite: true);
    }

    public RecorderSettings Clone() => JsonSerializer.Deserialize<RecorderSettings>(JsonSerializer.Serialize(this, Json), Json)!;

    /// <summary>What stops these settings from being used, in words for the settings window; empty if nothing.</summary>
    public List<string> Validate()
    {
        var problems = new List<string>();
        if (!IsFullPath(LibraryFolder)) problems.Add("Choose a library folder: a full path, such as C:\\Users\\you\\Music\\TrackTap.");
        if (IsOneFolder && !string.IsNullOrWhiteSpace(OneFolderPath) && !IsFullPath(OneFolderPath.Trim()))
            problems.Add("The folder for \"All in one folder\" must be a full path, such as D:\\Songs; leave it empty to use the library folder.");
        if (!IsFullPath(RecordingsFolder)) problems.Add("Choose a recordings folder: a full path.");
        try
        {
            Mp3.Validate();
        }
        catch (ArgumentException ex)
        {
            problems.Add(ex.Message);
        }
        foreach (var (name, template) in new[] { ("file name template", FileNameTemplate), ("template for incomplete songs", IncompleteTemplate) })
        {
            try
            {
                PathTemplate.Parse(template);
            }
            catch (FormatException ex)
            {
                problems.Add($"The {name}: {ex.Message}");
            }
        }
        if (MinimumIncompleteSeconds is < 0 or > 3600 || double.IsNaN(MinimumIncompleteSeconds))
            problems.Add("The shortest incomplete song to keep must be between 0 and 3600 seconds.");
        if (LookupEnabled && (Countries.Count == 0 || Countries.Any(c => c.Length != 2 || !c.All(char.IsAsciiLetter))))
            problems.Add("The lookup's storefront must be two-letter country codes, such as us, or us, cn.");
        return problems;
    }

    /// <summary>The exporter's options for a recording whose songs.jsonl is <paramref name="logPath"/>.</summary>
    public ExportOptions ToExportOptions(string? logPath) => new()
    {
        LibraryDirectory = SongsFolder,
        Encoder = Mp3,
        Template = FileNameTemplate,
        IncompleteTemplate = IncompleteTemplate,
        Incomplete = KeepIncomplete ? IncompletePolicy.Keep : IncompletePolicy.Discard,
        MinimumIncompleteSeconds = MinimumIncompleteSeconds,
        KeepUntitled = KeepUntitled,
        UntitledName = HasTarget ? TargetName : ExportOptions.DefaultUntitledName,
        LogPath = logPath,
    };

    /// <summary>The lookup's options, or null when it is off.</summary>
    public ITunesLookupOptions? ToLookupOptions(AppPaths paths) => LookupEnabled
        ? new ITunesLookupOptions { Countries = Countries, CacheDirectory = paths.LookupCacheDirectory }
        : null;

    private RecorderSettings FillBlanks(AppPaths paths)
    {
        if (string.IsNullOrWhiteSpace(LibraryFolder)) LibraryFolder = paths.DefaultLibraryDirectory;
        if (string.IsNullOrWhiteSpace(RecordingsFolder)) RecordingsFolder = paths.DefaultSessionsDirectory;
        if (string.IsNullOrWhiteSpace(LookupCountries)) LookupCountries = ITunesLookup.DefaultCountry();
        if (string.IsNullOrWhiteSpace(FileNameTemplate)) FileNameTemplate = PathTemplate.DefaultLibrary;
        if (string.IsNullOrWhiteSpace(IncompleteTemplate)) IncompleteTemplate = PathTemplate.DefaultIncomplete;
        if (string.IsNullOrWhiteSpace(TrackNames)) TrackNames = MediaSessionMatcher.Auto;
        Version = CurrentVersion;
        return this;
    }

    private static bool IsFullPath(string path) =>
        !string.IsNullOrWhiteSpace(path) && Path.IsPathFullyQualified(path) && path.IndexOfAny(Path.GetInvalidPathChars()) < 0;
}
