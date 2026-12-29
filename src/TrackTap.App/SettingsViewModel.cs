using System.Globalization;
using TrackTap.Core.Hosting;
using TrackTap.Core.Library;
using TrackTap.Core.Mp3;
using TrackTap.Core.Tagging;

namespace TrackTap.App;

/// <summary>An item of a choice list: the value it sets and how it reads.</summary>
public sealed record Choice(int Value, string Label);

/// <summary>An entry of the audio quality list: a preset, or "Custom" (no preset).</summary>
public sealed record QualityChoice(Mp3Preset? Preset, string Label, string Description)
{
    public static QualityChoice Custom { get; } = new(null, "Custom", "Any MP3 bitrate from 32 to 320 kbps, or any VBR level.");
}

/// <summary>How the library is laid out: by the default template, all in one folder, or by the user's template.</summary>
public enum FileLayout
{
    Folders,
    OneFolder,
    Custom,
}

/// <summary>The settings window (docs/architecture.md, "Settings"): an edited copy, checked as it changes, saved on Save.</summary>
public sealed class SettingsViewModel : ObservableObject
{
    private static readonly SongTags LookedUp = new()
    {
        Title = "Glass Harbor",
        Artist = "The Paper Lanterns",
        Album = "Night Ferries",
        AlbumArtist = "The Paper Lanterns",
        TrackNumber = 3,
        TrackCount = 11,
        DiscNumber = 1,
        DiscCount = 1,
        Year = 2019,
        Genre = "Alternative",
    };

    private static readonly SongTags FromPlayer = new() { Title = "Glass Harbor", Artist = "The Paper Lanterns", Album = "Night Ferries" };

    private readonly RecorderSettings _original;
    private string _libraryFolder;
    private bool _useVbr;
    private int _bitrate;
    private int _vbrQuality;
    private int _quieterDb;
    private string _template;
    private string _oneFolderPath;
    private bool _keepIncomplete;
    private string _minimumIncomplete;
    private bool _lookupEnabled;
    private string _lookupCountries;
    private bool _keepRaw;
    private string _recordingsFolder;
    private QualityChoice _quality;
    private FileLayout _layout;
    private string _problems = "";
    private string _previewLookedUp = "";
    private string _previewPlain = "";
    private bool _startWithWindows;
    private bool _keepUntitled;

    /// <param name="startWithWindows">Whether TrackTap starts at sign-in, or null where that can't be set (a --data-dir copy).</param>
    public SettingsViewModel(RecorderSettings settings, bool recording, bool? startWithWindows = null)
    {
        _original = settings.Clone();
        _libraryFolder = settings.LibraryFolder;
        _useVbr = settings.Encoding == Mp3Mode.VariableBitrate;
        _bitrate = settings.Bitrate;
        _vbrQuality = settings.VbrQuality;
        _quieterDb = settings.QuieterDb;
        // A level set by hand in settings.json is listed too, so the list always shows the one in use.
        VolumeChoices = new[] { 0, 3, 6, 9, 12 }.Append(_quieterDb).Distinct().Order()
            .Select(d => new Choice(d, d == 0 ? "As recorded" : $"{d} dB quieter"))
            .ToList();
        QualityChoices = [.. Mp3Presets.All.Select(p => new QualityChoice(p, p.Label, p.Description)), QualityChoice.Custom];
        _quality = QualityChoices.FirstOrDefault(c => c.Preset?.Settings.SameEncoding(settings.Mp3) == true) ?? QualityChoice.Custom;
        _template = settings.FileNameTemplate;
        _oneFolderPath = settings.OneFolderPath;
        _layout = _template == PathTemplate.DefaultLibrary ? FileLayout.Folders
            : _template == PathTemplate.FlatLibrary ? FileLayout.OneFolder
            : FileLayout.Custom;
        _keepIncomplete = settings.KeepIncomplete;
        _minimumIncomplete = settings.MinimumIncompleteSeconds.ToString("0.#", CultureInfo.InvariantCulture);
        _keepUntitled = settings.KeepUntitled;
        _lookupEnabled = settings.LookupEnabled;
        _lookupCountries = settings.LookupCountries;
        _keepRaw = settings.KeepRawRecordings;
        _recordingsFolder = settings.RecordingsFolder;
        Recording = recording;
        CanStartWithWindows = startWithWindows is not null;
        _startWithWindows = startWithWindows == true;
        Revalidate();
    }

    /// <summary>The Start with Windows option is shown; it isn't for a --data-dir copy.</summary>
    public bool CanStartWithWindows { get; }

    /// <summary>Kept in the registry, not settings.json, so it is applied on Save by the app (docs/architecture.md).</summary>
    public bool StartWithWindowsChoice
    {
        get => _startWithWindows;
        set => Set(ref _startWithWindows, value);
    }

    /// <summary>The choice to apply on Save, or null where the option isn't offered.</summary>
    public bool? StartWithWindows => CanStartWithWindows ? _startWithWindows : null;

    /// <summary>The presets, smallest first, then "Custom".</summary>
    public IReadOnlyList<QualityChoice> QualityChoices { get; }

    /// <summary>Every MP3 bitrate, with its size: "192 kbps (1.44 MB a minute)".</summary>
    public IReadOnlyList<Choice> BitrateChoices { get; } = Mp3Settings.Bitrates
        .Select(k => new Choice(k, $"{k} kbps ({Mp3Settings.Cbr(k).MegabytesPerMinute.ToString("0.0#", CultureInfo.InvariantCulture)} MB a minute)"))
        .ToList();

    /// <summary>Every VBR level with its typical bitrate: "-V 2: about 190 kbps".</summary>
    public IReadOnlyList<Choice> VbrChoices { get; } = Enumerable.Range(0, 10)
        .Select(v => new Choice(v, $"-V {v}: about {Mp3Settings.VbrAverageKbps[v]} kbps{(v == 0 ? " (best)" : v == 9 ? " (smallest)" : "")}"))
        .ToList();

    /// <summary>The volume the songs can be saved at: "As recorded", then quieter in steps of 3 dB.</summary>
    public IReadOnlyList<Choice> VolumeChoices { get; }

    /// <summary>The chosen preset, or Custom. Choosing a preset sets the encoding; Custom shows the controls for it.</summary>
    public QualityChoice SelectedQuality
    {
        get => _quality;
        set
        {
            if (value is null || !Set(ref _quality, value)) return;
            if (value.Preset?.Settings is { } preset)
            {
                Set(ref _useVbr, preset.Mode == Mp3Mode.VariableBitrate, nameof(UseVbr));
                OnPropertyChanged(nameof(UseCbr));
                if (preset.Mode == Mp3Mode.VariableBitrate) Set(ref _vbrQuality, preset.VbrQuality, nameof(VbrQuality));
                else Set(ref _bitrate, preset.Bitrate, nameof(Bitrate));
            }
            OnPropertyChanged(nameof(IsCustom));
            OnPropertyChanged(nameof(QualityDescription));
            Revalidate();
        }
    }

    public bool IsCustom => _quality.Preset is null;

    public string QualityDescription => _quality.Description;

    /// <summary>"About 0.96 MB a minute (3.8 MB for a four-minute song)."; "Typically …" for VBR, which varies.</summary>
    public string QualitySize
    {
        get
        {
            var mp3 = Build().Mp3;
            string perMinute = mp3.MegabytesPerMinute.ToString("0.0#", CultureInfo.InvariantCulture);
            string perSong = (mp3.MegabytesPerMinute * 4).ToString("0.0", CultureInfo.InvariantCulture);
            return $"{(mp3.Mode == Mp3Mode.VariableBitrate ? "Typically" : "About")} {perMinute} MB a minute ({perSong} MB for a four-minute song).";
        }
    }

    /// <summary>Artist and album folders: the default template.</summary>
    public bool LayoutFolders
    {
        get => _layout == FileLayout.Folders;
        set
        {
            if (value) SetLayout(FileLayout.Folders);
        }
    }

    /// <summary>Every song in one folder, named "Artist - Title".</summary>
    public bool LayoutOneFolder
    {
        get => _layout == FileLayout.OneFolder;
        set
        {
            if (value) SetLayout(FileLayout.OneFolder);
        }
    }

    /// <summary>The folder for "All in one folder"; empty means the library folder.</summary>
    public string OneFolderPath
    {
        get => _oneFolderPath;
        set
        {
            if (Change(ref _oneFolderPath, value)) OnPropertyChanged(nameof(OneFolderPathEmpty));
        }
    }

    /// <summary>The box is empty, so it shows the default folder in grey.</summary>
    public bool OneFolderPathEmpty => _oneFolderPath.Length == 0;

    /// <summary>The folder used when the box is empty: the library folder, as it is typed now.</summary>
    public string OneFolderPlaceholder => _libraryFolder;

    /// <summary>The user's own template, edited in the box.</summary>
    public bool LayoutCustom
    {
        get => _layout == FileLayout.Custom;
        set
        {
            if (value) SetLayout(FileLayout.Custom);
        }
    }

    private void SetLayout(FileLayout layout)
    {
        if (_layout == layout) return;
        _layout = layout;
        OnPropertyChanged(nameof(LayoutFolders));
        OnPropertyChanged(nameof(LayoutOneFolder));
        OnPropertyChanged(nameof(LayoutCustom));
        // A custom template starts from whatever the previous choice used.
        if (layout == FileLayout.Folders) Template = PathTemplate.DefaultLibrary;
        else if (layout == FileLayout.OneFolder) Template = PathTemplate.FlatLibrary;
    }

    /// <summary>A recording is running: changes apply from the next one.</summary>
    public bool Recording { get; }

    public string LibraryFolder
    {
        get => _libraryFolder;
        set
        {
            if (Change(ref _libraryFolder, value)) OnPropertyChanged(nameof(OneFolderPlaceholder));
        }
    }

    public bool UseVbr
    {
        get => _useVbr;
        set
        {
            if (Change(ref _useVbr, value)) OnPropertyChanged(nameof(UseCbr));
        }
    }

    public bool UseCbr
    {
        get => !_useVbr;
        set => UseVbr = !value;
    }

    public int Bitrate { get => _bitrate; set => Change(ref _bitrate, value); }

    public int VbrQuality { get => _vbrQuality; set => Change(ref _vbrQuality, value); }

    /// <summary>How much quieter than the recording the songs are saved, in dB.</summary>
    public int QuieterDb { get => _quieterDb; set => Change(ref _quieterDb, value); }

    public string Template { get => _template; set => Change(ref _template, value); }

    public bool KeepIncomplete
    {
        get => _keepIncomplete;
        set
        {
            if (Change(ref _keepIncomplete, value)) OnPropertyChanged(nameof(DiscardIncomplete));
        }
    }

    public bool DiscardIncomplete
    {
        get => !_keepIncomplete;
        set => KeepIncomplete = !value;
    }

    public string MinimumIncomplete { get => _minimumIncomplete; set => Change(ref _minimumIncomplete, value); }

    /// <summary>Keep sound the app named no track for, as dated recordings.</summary>
    public bool KeepUntitled { get => _keepUntitled; set => Change(ref _keepUntitled, value); }

    public bool LookupEnabled { get => _lookupEnabled; set => Change(ref _lookupEnabled, value); }

    public string LookupCountries { get => _lookupCountries; set => Change(ref _lookupCountries, value); }

    public bool KeepRaw { get => _keepRaw; set => Change(ref _keepRaw, value); }

    public string RecordingsFolder { get => _recordingsFolder; set => Change(ref _recordingsFolder, value); }

    /// <summary>What must be fixed before saving, one per line; empty when the settings are fine.</summary>
    public string Problems { get => _problems; private set => Set(ref _problems, value); }

    public bool CanSave => _problems.Length == 0;

    public string PreviewLookedUp { get => _previewLookedUp; private set => Set(ref _previewLookedUp, value); }

    public string PreviewPlain { get => _previewPlain; private set => Set(ref _previewPlain, value); }

    /// <summary>The settings as edited (only meaningful when <see cref="CanSave"/>).</summary>
    public RecorderSettings Build()
    {
        var s = _original.Clone();
        s.LibraryFolder = _libraryFolder.Trim();
        s.Encoding = _useVbr ? Mp3Mode.VariableBitrate : Mp3Mode.ConstantBitrate;
        s.Bitrate = _bitrate;
        s.VbrQuality = _vbrQuality;
        s.QuieterDb = _quieterDb;
        s.FileNameTemplate = _template;
        s.OneFolderPath = _oneFolderPath.Trim();
        s.KeepIncomplete = _keepIncomplete;
        s.MinimumIncompleteSeconds = ParseSeconds(_minimumIncomplete) ?? -1;
        s.KeepUntitled = _keepUntitled;
        s.LookupEnabled = _lookupEnabled;
        s.LookupCountries = _lookupCountries.Trim();
        s.KeepRawRecordings = _keepRaw;
        s.RecordingsFolder = _recordingsFolder.Trim();
        return s;
    }

    private bool Change<T>(ref T field, T value, [System.Runtime.CompilerServices.CallerMemberName] string? name = null)
    {
        if (!Set(ref field, value, name)) return false;
        Revalidate();
        return true;
    }

    private void Revalidate()
    {
        OnPropertyChanged(nameof(QualitySize));
        var settings = Build();
        var problems = settings.Validate();
        if (ParseSeconds(_minimumIncomplete) is null)
        {
            problems.RemoveAll(p => p.StartsWith("The shortest incomplete song", StringComparison.Ordinal));
            problems.Add("Enter the shortest incomplete song to keep as a number of seconds, such as 30.");
        }
        Problems = string.Join("\n", problems);
        OnPropertyChanged(nameof(CanSave));
        try
        {
            var template = PathTemplate.Parse(_template);
            PreviewLookedUp = Preview(template, LookedUp);
            PreviewPlain = Preview(template, FromPlayer);
        }
        catch (FormatException)
        {
            PreviewLookedUp = PreviewPlain = "—";
        }
    }

    private static string Preview(PathTemplate template, SongTags tags) => string.Join("\\", template.NamesFor(tags)) + ".mp3";

    private static double? ParseSeconds(string text) =>
        double.TryParse(text.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out double v) ? v
        : double.TryParse(text.Trim(), NumberStyles.Float, CultureInfo.CurrentCulture, out v) ? v
        : null;
}
