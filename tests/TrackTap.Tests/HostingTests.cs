using System.Text.Json;
using TrackTap.Core.Hosting;
using TrackTap.Core.Library;
using TrackTap.Core.Locator;
using TrackTap.Core.Metadata;
using TrackTap.Core.Monitoring;
using TrackTap.Core.Mp3;
using TrackTap.Core.Segmenting;
using TrackTap.Core.Storage;
using TrackTap.Core.Tagging;

namespace TrackTap.Tests;

public class RecorderSettingsTests : IDisposable
{
    private readonly TempDir _dir = new();
    private readonly AppPaths _paths;

    public RecorderSettingsTests() => _paths = AppPaths.Under(_dir.Path);

    public void Dispose() => _dir.Dispose();

    [Fact]
    public void TheDefaultsAreThePlansAndValid()
    {
        var s = RecorderSettings.Defaults(_paths);

        Assert.Equal(_paths.DefaultLibraryDirectory, s.LibraryFolder);
        Assert.Equal(_paths.DefaultSessionsDirectory, s.RecordingsFolder);
        Assert.Equal(Mp3Settings.Cbr(128), s.Mp3);
        Assert.Equal(0, s.QuieterDb);
        Assert.Equal(PathTemplate.DefaultLibrary, s.FileNameTemplate);
        Assert.True(s.KeepIncomplete);
        Assert.Equal(30, s.MinimumIncompleteSeconds);
        Assert.False(s.LookupEnabled);
        Assert.Equal(2, s.LookupCountries.Length);
        Assert.False(s.KeepRawRecordings);
        Assert.False(s.ChecklistDone);
        Assert.Empty(s.Validate());
    }

    [Fact]
    public void TheDefaultPathsAreTheUsersFolders()
    {
        var paths = AppPaths.Default;
        Assert.EndsWith(@"\TrackTap", paths.RoamingDirectory);
        Assert.Contains(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), paths.SettingsFile);
        Assert.StartsWith(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), paths.DefaultSessionsDirectory);
        Assert.StartsWith(Environment.GetFolderPath(Environment.SpecialFolder.MyMusic), paths.DefaultLibraryDirectory);
    }

    [Fact]
    public void SettingsSurviveASaveAndALoad()
    {
        var s = RecorderSettings.Defaults(_paths);
        s.Encoding = Mp3Mode.VariableBitrate;
        s.VbrQuality = 2;
        s.QuieterDb = 6;
        s.KeepIncomplete = false;
        s.MinimumIncompleteSeconds = 12.5;
        s.LookupEnabled = true;
        s.LookupCountries = "us, cn";
        s.KeepRawRecordings = true;
        s.ChecklistDone = true;
        s.FileNameTemplate = @"{artist}\{title}";

        s.Save(_paths);
        var (loaded, problem) = RecorderSettings.Load(_paths);

        Assert.Null(problem);
        Assert.Equal(JsonSerializer.Serialize(s), JsonSerializer.Serialize(loaded));
        Assert.False(File.Exists(_paths.SettingsFile + ".tmp"));
        string json = File.ReadAllText(_paths.SettingsFile);
        Assert.Contains("\"encoding\": \"variableBitrate\"", json);
        Assert.Contains("\"quieterDb\": 6", json);
        Assert.Contains("\"lookupCountries\": \"us, cn\"", json);
    }

    [Fact]
    public void NoFileGivesTheDefaults()
    {
        var (s, problem) = RecorderSettings.Load(_paths);
        Assert.Null(problem);
        Assert.Equal(_paths.DefaultLibraryDirectory, s.LibraryFolder);
    }

    [Fact]
    public void AnOlderOrPartialFileKeepsTheDefaultsForWhatItLacks()
    {
        Directory.CreateDirectory(_paths.RoamingDirectory);
        File.WriteAllText(_paths.SettingsFile, """{ "bitrate": 192, "checklistDone": true }""");

        var (s, problem) = RecorderSettings.Load(_paths);

        Assert.Null(problem);
        Assert.Equal((192, 0, true, true), (s.Bitrate, s.QuieterDb, s.ChecklistDone, s.KeepIncomplete));
        Assert.Equal(_paths.DefaultLibraryDirectory, s.LibraryFolder);
        Assert.Equal(PathTemplate.DefaultLibrary, s.FileNameTemplate);
    }

    [Fact]
    public void ADamagedFileIsSetAsideAndTheDefaultsUsed()
    {
        Directory.CreateDirectory(_paths.RoamingDirectory);
        File.WriteAllText(_paths.SettingsFile, "{ this isn't JSON");

        var (s, problem) = RecorderSettings.Load(_paths);

        Assert.NotNull(problem);
        Assert.Contains("defaults", problem);
        Assert.Equal("{ this isn't JSON", File.ReadAllText(_paths.SettingsFile + ".bad"));
        Assert.Equal(128, s.Bitrate);
    }

    [Theory]
    [InlineData("bitrate")]
    [InlineData("vbr")]
    [InlineData("volume")]
    [InlineData("template")]
    [InlineData("library")]
    [InlineData("minimum")]
    [InlineData("countries")]
    public void ProblemsAreFoundAndNamed(string what)
    {
        var s = RecorderSettings.Defaults(_paths);
        switch (what)
        {
            case "bitrate": s.Bitrate = 130; break;
            case "vbr": s.Encoding = Mp3Mode.VariableBitrate; s.VbrQuality = 11; break;
            case "volume": s.QuieterDb = 13; break;
            case "template": s.FileNameTemplate = "{artist}\\{nope}"; break;
            case "library": s.LibraryFolder = "Music"; break;
            case "minimum": s.MinimumIncompleteSeconds = -1; break;
            case "countries": s.LookupEnabled = true; s.LookupCountries = "usa"; break;
        }

        Assert.Single(s.Validate());
    }

    [Fact]
    public void StorefrontsMatterOnlyWithTheLookupOn()
    {
        var s = RecorderSettings.Defaults(_paths);
        s.LookupCountries = "usa";
        Assert.Empty(s.Validate());
        Assert.Null(s.ToLookupOptions(_paths));

        s.LookupEnabled = true;
        s.LookupCountries = " us, CN;jp ";
        Assert.Equal(["us", "cn", "jp"], s.Countries);
        var lookup = s.ToLookupOptions(_paths)!;
        Assert.Equal(["us", "cn", "jp"], lookup.Countries);
        Assert.Equal(_paths.LookupCacheDirectory, lookup.CacheDirectory);
    }

    [Fact]
    public void TheSettingsBecomeTheExportersOptions()
    {
        var s = RecorderSettings.Defaults(_paths);
        s.KeepIncomplete = false;
        s.MinimumIncompleteSeconds = 45;
        s.Encoding = Mp3Mode.VariableBitrate;
        s.QuieterDb = 9;

        var options = s.ToExportOptions("songs.jsonl");

        Assert.Equal(s.LibraryFolder, options.LibraryDirectory);
        Assert.Equal(Mp3Settings.Vbr(5) with { QuieterDb = 9 }, options.Encoder);
        Assert.Equal(IncompletePolicy.Discard, options.Incomplete);
        Assert.Equal(45, options.MinimumIncompleteSeconds);
        Assert.Equal("songs.jsonl", options.LogPath);
        Assert.Null(options.Lookup);
    }

    [Fact]
    public void TheAppToRecordAndItsTrackNamesAreRemembered()
    {
        var s = RecorderSettings.Defaults(_paths);
        Assert.False(s.HasTarget);
        Assert.Equal("", s.TargetName);
        Assert.Equal((MediaSessionMatcher.Auto, true), (s.TrackNames, s.KeepUntitled));
        Assert.Equal(ExportOptions.DefaultUntitledName, s.ToExportOptions(null).UntitledName);
        Assert.Empty(s.Validate()); // choosing the app is the main window's job, not a settings problem

        s.TargetApp = "HarborPlayer.exe";
        Assert.Equal("HarborPlayer", s.TargetName);
        s.TargetAppName = "Harbor Player";
        s.TrackNames = "browser.exe";
        s.KeepUntitled = false;
        s.Save(_paths);
        var (loaded, _) = RecorderSettings.Load(_paths);

        Assert.True(loaded.HasTarget);
        Assert.Equal(("HarborPlayer.exe", "Harbor Player", "browser.exe", false), (loaded.TargetApp, loaded.TargetName, loaded.TrackNames, loaded.KeepUntitled));
        var export = loaded.ToExportOptions(null);
        Assert.Equal(("Harbor Player", false), (export.UntitledName, export.KeepUntitled));
    }

    [Fact]
    public void AllInOneFolderCanHaveAFolderOfItsOwn()
    {
        var s = RecorderSettings.Defaults(_paths);
        string elsewhere = Path.Combine(_dir.Path, "songs");

        // Empty, the songs go to the library folder, as before.
        s.FileNameTemplate = PathTemplate.FlatLibrary;
        Assert.True(s.IsOneFolder);
        Assert.Equal(s.LibraryFolder, s.SongsFolder);
        Assert.Equal(s.LibraryFolder, s.ToExportOptions(null).LibraryDirectory);

        s.OneFolderPath = $"  {elsewhere} ";
        Assert.Equal(elsewhere, s.SongsFolder);
        Assert.Equal(elsewhere, s.ToExportOptions(null).LibraryDirectory);
        Assert.Empty(s.Validate());

        // The folder belongs to that layout only: with folders per artist and album, it is the library again.
        s.FileNameTemplate = PathTemplate.DefaultLibrary;
        Assert.False(s.IsOneFolder);
        Assert.Equal(s.LibraryFolder, s.SongsFolder);
        Assert.Equal(s.LibraryFolder, s.ToExportOptions(null).LibraryDirectory);

        s.Save(_paths);
        Assert.Equal($"  {elsewhere} ", RecorderSettings.Load(_paths).Settings.OneFolderPath);
    }

    [Fact]
    public void TheOneFolderPathMustBeAFullPathWhenItIsUsed()
    {
        var s = RecorderSettings.Defaults(_paths);
        s.OneFolderPath = "Songs";
        Assert.Empty(s.Validate()); // not used by the layout chosen

        s.FileNameTemplate = PathTemplate.FlatLibrary;
        Assert.Contains("All in one folder", Assert.Single(s.Validate()));

        s.OneFolderPath = "   ";
        Assert.Empty(s.Validate());
        Assert.Equal(s.LibraryFolder, s.SongsFolder);
    }

    [Fact]
    public void ABlankTrackNamesSettingMeansAutomatic()
    {
        Directory.CreateDirectory(_paths.RoamingDirectory);
        File.WriteAllText(_paths.SettingsFile, """{ "trackNames": "" }""");
        Assert.Equal(MediaSessionMatcher.Auto, RecorderSettings.Load(_paths).Settings.TrackNames);
    }

    [Fact]
    public void AnEditedCopyLeavesTheOriginalAlone()
    {
        var s = RecorderSettings.Defaults(_paths);
        var copy = s.Clone();
        copy.Bitrate = 320;
        Assert.Equal(128, s.Bitrate);
    }
}

public class RawAudioTests
{
    private static ExportResult Result(ExportOutcome outcome) =>
        new(new Segment(1, null, [new FrameRange(0, 1)], 0, 1, null, SegmentStatus.Complete, SegmentIssues.None, 0, 0),
            outcome, new SongTags(), LookupOutcome.Off);

    [Fact]
    public void RawAudioGoesOnlyWhenEverySongIsSafe()
    {
        var clean = new SessionManifest();
        var withErrors = new SessionManifest { Errors = { "writing failed" } };
        ExportResult[] fine = [Result(ExportOutcome.Written), Result(ExportOutcome.Discarded)];

        Assert.True(RawAudio.ShouldDelete(keep: false, clean, fine));
        Assert.True(RawAudio.ShouldDelete(keep: false, clean, []));
        Assert.False(RawAudio.ShouldDelete(keep: true, clean, fine));
        Assert.False(RawAudio.ShouldDelete(keep: false, clean, [.. fine, Result(ExportOutcome.Failed)]));
        Assert.False(RawAudio.ShouldDelete(keep: false, withErrors, fine));
    }

    [Fact]
    public void DeletingRemovesOnlyTheChunks()
    {
        using var dir = new TempDir();
        string[] chunks = ["chunk-0001.wav", "chunk-0001.idx", "chunk-0002.wav", "chunk-0002.idx"];
        string[] kept = ["session.json", "events.jsonl", "monitor.jsonl", "songs.jsonl", "covers.jsonl"];
        foreach (string name in chunks) File.WriteAllBytes(dir.File(name), new byte[100]);
        foreach (string name in kept) File.WriteAllText(dir.File(name), "{}");
        Directory.CreateDirectory(dir.File("covers"));
        File.WriteAllBytes(Path.Combine(dir.Path, "covers", "abc.jpg"), [1, 2, 3]);

        Assert.Equal(400, RawAudio.Size(dir.Path));
        Assert.True(RawAudio.Delete(dir.Path));

        Assert.All(chunks, name => Assert.False(File.Exists(dir.File(name))));
        Assert.All(kept, name => Assert.True(File.Exists(dir.File(name))));
        Assert.True(File.Exists(Path.Combine(dir.Path, "covers", "abc.jpg")));
        Assert.Equal(0, RawAudio.Size(dir.Path));
    }
}

public class ChecklistTests
{
    private const string App = "Harbor Player";

    private static ChecklistMeasurement Playing(float volume = 1, bool muted = false, int? rate = 44100) =>
        new(true, new AudioSessionInfo(1, "Speakers", SessionActivity.Active, volume, muted, 0.2f, rate is { } r ? new DeviceFormat(r, 2, 24) : null));

    [Fact]
    public void ItListsTheSettingsThatKeepARecordingFaithful()
    {
        Assert.Equal(8, Checklist.Items.Count);
        Assert.Equal([Checklist.MixerVolume, Checklist.DeviceFormat], Checklist.Items.Where(i => i.Measured).Select(i => i.Name));
        Assert.Single(Checklist.Items, i => i.InfoOnly);
        Assert.Contains(Checklist.Items, i => i.Name == "Crossfade" && i.Setting == "Off");
    }

    [Fact]
    public void WithoutAChosenAppNothingCanBeMeasured()
    {
        var nothing = new ChecklistMeasurement(false, null);
        Assert.Equal(CheckState.Unknown, Checklist.MixerVerdict(nothing, "").State);
        Assert.Contains("Choose the app", Checklist.MixerVerdict(nothing, "").Text);
        Assert.Contains("Choose the app", Checklist.DeviceVerdict(nothing, "").Text);
    }

    [Fact]
    public void TheMixerVolumeIsJudged()
    {
        Assert.Equal(CheckState.Ok, Checklist.MixerVerdict(Playing(), App).State);
        Assert.Equal(CheckState.Ok, Checklist.MixerVerdict(Playing(0.999f), App).State);
        var low = Checklist.MixerVerdict(Playing(0.8f), App);
        Assert.Equal(CheckState.Warning, low.State);
        Assert.Equal("Harbor Player is at 80% in the Windows volume mixer: set it to 100%.", low.Text);
        Assert.Equal(CheckState.Warning, Checklist.MixerVerdict(Playing(muted: true), App).State);
        Assert.Equal(CheckState.Warning, Checklist.MixerVerdict(Playing(0f), App).State);
        Assert.Equal(CheckState.Unknown, Checklist.MixerVerdict(new ChecklistMeasurement(true, null), App).State);
        Assert.Equal(CheckState.Unknown, Checklist.MixerVerdict(new ChecklistMeasurement(false, null), App).State);
    }

    [Fact]
    public void TheDevicesFormatIsJudged()
    {
        Assert.Equal(CheckState.Ok, Checklist.DeviceVerdict(Playing(), App).State);
        var resampled = Checklist.DeviceVerdict(Playing(rate: 96000), App);
        Assert.Equal(CheckState.Warning, resampled.State);
        Assert.Contains("96 kHz", resampled.Text);
        Assert.Contains("restart Harbor Player", resampled.Text);
        Assert.Equal(CheckState.Unknown, Checklist.DeviceVerdict(Playing(rate: null), App).State);
        Assert.Equal(CheckState.Unknown, Checklist.DeviceVerdict(new ChecklistMeasurement(false, null), App).State);
    }

    private sealed class FakeScanner(TargetScan scan) : ITargetScanner
    {
        public TargetScan Scan() => scan;
    }

    [Fact]
    public void MeasuringPrefersTheActiveSession()
    {
        var candidate = new ProcessCandidate(7, null, "Player.exe");
        var inactive = new AudioSessionInfo(7, "Speakers", SessionActivity.Inactive, 0.5f, false, 0);
        var active = new AudioSessionInfo(7, "Speakers", SessionActivity.Active, 1f, false, 0.3f);

        var m = Checklist.Measure(new FakeScanner(new TargetScan([candidate], [inactive, active])));

        Assert.True(m.Running);
        Assert.Same(active, m.Session);
        Assert.False(Checklist.Measure(new FakeScanner(TargetScan.Empty)).Running);
    }
}

public class FileLogTests
{
    [Fact]
    public void LinesAreStampedAndTheFileRollsDaily()
    {
        using var dir = new TempDir();
        var now = new DateTime(2026, 12, 12, 23, 59, 58);
        using (var log = new FileLog(dir.Path, () => now))
        {
            log.Write("first");
            now = now.AddSeconds(3);
            log.Write("second\nwith a line break");
        }

        Assert.Equal(["23:59:58.000  first"], File.ReadAllLines(Path.Combine(dir.Path, "app-20261212.log")));
        Assert.Equal(["00:00:01.000  second | with a line break"], File.ReadAllLines(Path.Combine(dir.Path, "app-20261213.log")));
    }

    [Fact]
    public void ManyThreadsCanWriteAtOnce()
    {
        using var dir = new TempDir();
        using (var log = new FileLog(dir.Path))
            Parallel.For(0, 200, i => log.Write($"line {i}"));

        Assert.Equal(200, File.ReadAllLines(Directory.GetFiles(dir.Path).Single()).Length);
    }

    [Fact]
    public void AFailureThatRepeatsIsLoggedOnceUntilItChangesOrEnds()
    {
        using var dir = new TempDir();
        using (var log = new FileLog(dir.Path, () => new DateTime(2026, 12, 28, 18, 0, 0)))
        {
            var retry = new RetryLog(log, "Reading the list");
            retry.Worked(); // nothing has failed, so there is nothing to say
            for (int i = 0; i < 5; i++) retry.Failed(new InvalidOperationException("the first problem"));
            retry.Failed(new IOException("another one"));
            retry.Worked();
            retry.Worked();
            retry.Failed(new InvalidOperationException("the first problem"));
        }

        var lines = File.ReadAllLines(Path.Combine(dir.Path, "app-20261228.log")).Select(l => l["18:00:00.000  ".Length..]).ToList();
        Assert.Collection(lines,
            l => Assert.StartsWith("Reading the list failed; it is tried again. System.InvalidOperationException: the first problem", l),
            l => Assert.StartsWith("Reading the list failed; it is tried again. System.IO.IOException: another one", l),
            l => Assert.Equal("Reading the list works again", l),
            l => Assert.StartsWith("Reading the list failed; it is tried again. System.InvalidOperationException: the first problem", l));
    }
}

public class SongTextTests
{
    private static ExportResult Result(SegmentStatus status, SegmentIssues issues, ExportOutcome outcome = ExportOutcome.Written, string? detail = null) =>
        new(new Segment(1, TrackInfo.From("Glass Harbor", "The Paper Lanterns — Night Ferries", null), [new FrameRange(0, 44100 * 200)], 0, 44100 * 200, 200,
                status, issues, 0, 0),
            outcome, new SongTags { Title = "Glass Harbor" }, LookupOutcome.Off, Detail: detail);

    [Fact]
    public void EachOutcomeHasAMarkAndAReason()
    {
        Assert.Equal((SongMark.Complete, ""), Describe(Result(SegmentStatus.Complete, SegmentIssues.None)));
        Assert.Equal((SongMark.Altered, "A pause was cut out"), Describe(Result(SegmentStatus.Altered, SegmentIssues.Paused)));
        Assert.Equal((SongMark.Incomplete, "Joined mid-song, shorter than the song (skipped?)"),
            Describe(Result(SegmentStatus.Incomplete, SegmentIssues.JoinedMidSong | SegmentIssues.Shorter)));
        Assert.Equal((SongMark.NotKept, "Not kept: incomplete and shorter than 30 s (audio lost)"),
            Describe(Result(SegmentStatus.Incomplete, SegmentIssues.LostAudio, ExportOutcome.Discarded, "incomplete and shorter than 30 s")));
        Assert.Equal((SongMark.Failed, "Couldn't be saved: disk full"),
            Describe(Result(SegmentStatus.Complete, SegmentIssues.None, ExportOutcome.Failed, "disk full")));
    }

    private static (SongMark, string) Describe(ExportResult r) => (SongText.Mark(r), SongText.Reason(r));

    [Fact]
    public void AnUntitledRecordingSaysTheAppNamedNoTrack()
    {
        var segment = new Segment(1, null, [new FrameRange(0, 44100 * 60)], 0, 44100 * 60, null, SegmentStatus.Untitled, SegmentIssues.LostAudio, 0, 0);
        var kept = new ExportResult(segment, ExportOutcome.Written, new SongTags { Title = "Harbor Player 2026-12-13 20.41.07" }, LookupOutcome.Off);
        Assert.Equal((SongMark.Untitled, "The app named no track for this sound; audio lost"), Describe(kept));
        Assert.Equal("No track", SongText.MarkText(SongMark.Untitled));
        Assert.Equal(SongMark.NotKept, SongText.Mark(kept with { Outcome = ExportOutcome.Discarded, Detail = "recordings without track names aren't kept" }));
    }

    [Theory]
    [InlineData(0, "0:00")]
    [InlineData(187.4, "3:07")]
    [InlineData(3723, "1:02:03")]
    public void LengthsReadLikeAPlayers(double seconds, string text) => Assert.Equal(text, SongText.Length(seconds));
}
