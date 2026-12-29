using TrackTap.Core.Library;
using TrackTap.Core.Metadata;
using TrackTap.Core.Monitoring;
using TrackTap.Core.Mp3;
using TrackTap.Core.Segmenting;
using TrackTap.Core.Storage;
using TrackTap.Core.Tagging;

namespace TrackTap.Tests;

public class SongExporterTests : IDisposable
{
    private const int Second = 44100;
    private readonly TempDir _dir = new();
    private readonly MemoryAudioSource _audio = new(Signal.Tone(Second * 12));

    public void Dispose() => _dir.Dispose();

    private string Library => _dir.File("library");

    private string Log => _dir.File("songs.jsonl");

    private SongExporter Exporter(IncompletePolicy incomplete = IncompletePolicy.Keep, ITrackLookup? lookup = null, IAudioSource? audio = null) =>
        new(new ExportOptions { LibraryDirectory = Library, LogPath = Log, Incomplete = incomplete, Lookup = lookup, AudioWait = TimeSpan.FromMilliseconds(300) },
            () => audio ?? _audio);

    private SongExporter Exporter(ExportOptions options) => new(options with { AudioWait = TimeSpan.FromMilliseconds(300) }, () => _audio);

    private static Segment Song(int number, string title, SegmentStatus status = SegmentStatus.Complete, SegmentIssues issues = SegmentIssues.None,
        long start = 0, long end = Second * 3, string line = "The Paper Lanterns — Night Ferries") =>
        new(number, TrackInfo.From(title, line, null), [new FrameRange(start, end)], start, end, (end - start) / (double)Second, status, issues, 0, 0);

    [Fact]
    public void ACompleteSongBecomesATaggedMp3UnderItsArtistAndAlbum()
    {
        using var exporter = Exporter();
        byte[] cover = TestImages.Jpeg(800, 800);

        exporter.Enqueue(Song(1, "Glass Harbor"), cover);
        var result = Assert.Single(exporter.Complete());

        Assert.Equal(ExportOutcome.Written, result.Outcome);
        Assert.Equal(Path.Combine("The Paper Lanterns", "Night Ferries", "Glass Harbor.mp3"), result.RelativePath);
        Assert.Equal(Path.Combine(Path.GetFullPath(Library), result.RelativePath!), result.Path);
        var info = Mp3Info.Read(result.Path!);
        Assert.Equal(Second * 3, info.Samples);
        var (tags, version, pictures, _) = Mp3Tagger.Read(result.Path!);
        Assert.Equal((3, 1), (version, pictures));
        Assert.Equal(new SongTags { Title = "Glass Harbor", Artist = "The Paper Lanterns", Album = "Night Ferries" }, tags);
        Assert.Equal((600, 600), (result.Cover!.Width, result.Cover.Height));

        var record = Assert.Single(SongRecord.ReadAll(Log));
        Assert.Equal(("written", "complete", result.RelativePath), (record.Outcome, record.Status, record.File));
        Assert.Equal(tags, record.Tags);
        Assert.Equal("off", record.Lookup);
        Assert.Equal(576, record.EncoderDelay);
    }

    [Fact]
    public void IncompleteSongsGoToTheirOwnFolderOrAreDiscarded()
    {
        var song = Song(2, "Glass Harbor", SegmentStatus.Incomplete, SegmentIssues.Shorter);
        using (var keeping = Exporter())
        {
            keeping.Enqueue(song, null);
            Assert.Equal(Path.Combine("_Incomplete", "The Paper Lanterns - Glass Harbor.mp3"), keeping.Complete().Single().RelativePath);
        }
        using var discarding = Exporter(IncompletePolicy.Discard);
        discarding.Enqueue(song, null);

        var result = discarding.Complete().Single();

        Assert.Equal(ExportOutcome.Discarded, result.Outcome);
        Assert.Null(result.Path);
        Assert.Single(Directory.GetFiles(Library, "*.mp3", SearchOption.AllDirectories));
        Assert.Equal(["written", "discarded"], SongRecord.ReadAll(Log).Select(r => r.Outcome));
    }

    [Fact]
    public void ShortIncompleteSongsAreNotKept()
    {
        using var exporter = new SongExporter(
            new ExportOptions { LibraryDirectory = Library, LogPath = Log, MinimumIncompleteSeconds = 4 }, () => _audio);

        exporter.Enqueue(Song(1, "Fragment", SegmentStatus.Incomplete, SegmentIssues.Shorter), null);          // 3 s
        exporter.Enqueue(Song(2, "Long Enough", SegmentStatus.Incomplete, SegmentIssues.JoinedMidSong, start: Second * 3, end: Second * 8), null);
        exporter.Enqueue(Song(3, "Short But Whole", start: Second * 8, end: Second * 10), null);                // complete, 2 s
        var results = exporter.Complete();

        Assert.Equal([ExportOutcome.Discarded, ExportOutcome.Written, ExportOutcome.Written], results.Select(r => r.Outcome));
        Assert.Equal("incomplete and shorter than 4 s", results[0].Detail);
    }

    [Fact]
    public void AnAlteredSongIsWholeSoItGoesToTheLibrary()
    {
        using var exporter = Exporter();
        var paused = Song(3, "Glass Harbor", SegmentStatus.Altered, SegmentIssues.Paused) with
        {
            Parts = [new FrameRange(0, Second), new FrameRange(Second * 5, Second * 7)],
        };

        exporter.Enqueue(paused, null);
        var result = exporter.Complete().Single();

        Assert.DoesNotContain("_Incomplete", result.RelativePath);
        Assert.Equal(Second * 3, Mp3Info.Read(result.Path!).Samples);
    }

    [Fact]
    public void TheOneFolderLayoutPutsEverySongInTheLibraryFolder()
    {
        using var exporter = new SongExporter(new ExportOptions { LibraryDirectory = Library, Template = PathTemplate.FlatLibrary }, () => _audio);

        exporter.Enqueue(Song(1, "Glass Harbor"), null);
        exporter.Enqueue(Song(2, "Glass Harbor", start: Second * 3, end: Second * 6, line: "The Paper Lanterns — Harbor Songs"), null);
        exporter.Enqueue(Song(3, "Low Tide Lights", SegmentStatus.Incomplete, SegmentIssues.JoinedMidSong, start: Second * 6, end: Second * 9), null);
        var results = exporter.Complete();

        Assert.Equal(["The Paper Lanterns - Glass Harbor.mp3", "The Paper Lanterns - Glass Harbor (2).mp3",
            Path.Combine("_Incomplete", "The Paper Lanterns - Low Tide Lights.mp3")], results.Select(r => r.RelativePath));
    }

    [Fact]
    public void ACustomTemplateWhoseFieldsAreMissingFallsBackToTheDefaultLayout()
    {
        // {year} and {track} come only from the lookup, which is off here.
        using var exporter = new SongExporter(
            new ExportOptions { LibraryDirectory = Library, Template = @"{artist}\{year} - {album}\{track:00} {title}" }, () => _audio);

        exporter.Enqueue(Song(1, "Glass Harbor"), null);

        Assert.Equal(Path.Combine("The Paper Lanterns", "Night Ferries", "Glass Harbor.mp3"), exporter.Complete().Single().RelativePath);
    }

    [Fact]
    public void RepeatsOfASongGetNumberedNames()
    {
        using var exporter = Exporter();
        for (int i = 1; i <= 3; i++) exporter.Enqueue(Song(i, "Glass Harbor", start: Second * (i - 1) * 3, end: Second * i * 3), null);

        var names = exporter.Complete().Select(r => Path.GetFileName(r.Path)).ToList();

        Assert.Equal(["Glass Harbor.mp3", "Glass Harbor (2).mp3", "Glass Harbor (3).mp3"], names);
    }

    private sealed class StubLookup : ITrackLookup
    {
        public List<string> Asked { get; } = [];

        public LookupOutcome Find(TrackInfo track, double? durationSeconds, CancellationToken cancel = default)
        {
            Asked.Add(track.Title);
            return new LookupOutcome(LookupStatus.Matched, new TrackMetadata
            {
                ArtistName = "The Paper Lanterns", CollectionName = "Night Ferries", AlbumArtist = "The Paper Lanterns",
                TrackNumber = 3, TrackCount = 11, DiscNumber = 1, DiscCount = 1, Year = 2019, Genre = "Alternative",
                TrackId = 1001, CollectionId = 100,
            }, Requests: 2);
        }
    }

    [Fact]
    public void TheLookupFillsInTheTagsAndTheTrackNumber()
    {
        var lookup = new StubLookup();
        using var exporter = Exporter(lookup: lookup);

        exporter.Enqueue(Song(1, "Glass Harbor"), null);
        var result = exporter.Complete().Single();

        Assert.Equal(Path.Combine("The Paper Lanterns", "Night Ferries", "03 Glass Harbor.mp3"), result.RelativePath);
        var tags = Mp3Tagger.Read(result.Path!).Tags;
        Assert.Equal((3, 11, 2019, "Alternative", "The Paper Lanterns"), (tags.TrackNumber, tags.TrackCount, tags.Year, tags.Genre, tags.AlbumArtist));
        var record = SongRecord.ReadAll(Log).Single();
        Assert.Equal((1001L, 100L), (record.CatalogueTrackId, record.CatalogueAlbumId));
        Assert.StartsWith("matched", record.Lookup);
    }

    [Fact]
    public void ADiscardedSongIsNotLookedUp()
    {
        var lookup = new StubLookup();
        using var exporter = Exporter(IncompletePolicy.Discard, lookup);

        exporter.Enqueue(Song(1, "Glass Harbor", SegmentStatus.Incomplete, SegmentIssues.JoinedMidSong), null);
        exporter.Complete();

        Assert.Empty(lookup.Asked);
    }

    [Fact]
    public void AudioThatNeverArrivesFailsTheSongAndLeavesNoFiles()
    {
        using var exporter = Exporter(audio: new MemoryAudioSource(Signal.Tone(Second)));

        exporter.Enqueue(Song(1, "Glass Harbor"), null);
        var result = exporter.Complete().Single();

        Assert.Equal(ExportOutcome.Failed, result.Outcome);
        Assert.Contains("frames reached", result.Detail);
        Assert.False(Directory.Exists(Library), "an empty album folder was left");
        Assert.Equal("failed", SongRecord.ReadAll(Log).Single().Outcome);
    }

    private static Segment Untitled(int number, long start, long end, long startHns = 0) =>
        new(number, null, [new FrameRange(start, end)], start, end, null, SegmentStatus.Untitled, SegmentIssues.None, startHns, startHns);

    [Fact]
    public void AnUntitledRecordingIsNamedAfterTheAppAndTheTimeOfItsFirstSound()
    {
        // The session began at 20:15:00 local time, at QPC time 1 000 s; the sound began 62 s later.
        var began = new DateTimeOffset(new DateTime(2026, 12, 13, 20, 15, 0, DateTimeKind.Local));
        using var exporter = Exporter(new ExportOptions
        {
            LibraryDirectory = Library,
            LogPath = Log,
            UntitledName = "Harbor Player",
            TimeOf = hns => began + TimeSpan.FromTicks(hns - 10_000_000_000),
        });

        exporter.Enqueue(Untitled(1, 0, 6 * Second, startHns: 10_000_000_000 + 620_000_000), null);
        var result = exporter.Complete().Single();

        Assert.Equal(ExportOutcome.Written, result.Outcome);
        // Songs go in folders, so these get a folder of their own, named after the app.
        Assert.Equal(Path.Combine("Harbor Player", "Harbor Player 2026-12-13 20.16.02.mp3"), result.RelativePath);
        var (tags, _, pictures, _) = Mp3Tagger.Read(result.Path!);
        Assert.Equal("Harbor Player 2026-12-13 20.16.02", tags.Title);
        Assert.Equal("", tags.Artist);
        Assert.Equal(0, pictures);
        Assert.Equal("untitled", SongRecord.ReadAll(Log).Single().Status);
    }

    [Fact]
    public void WithEverySongInOneFolderUntitledRecordingsGoThereToo()
    {
        using var exporter = Exporter(new ExportOptions
        {
            LibraryDirectory = Library,
            Template = PathTemplate.FlatLibrary,
            UntitledName = "Harbor: Player?",
            TimeOf = _ => new DateTimeOffset(new DateTime(2026, 12, 13, 9, 5, 7, DateTimeKind.Local)),
        });

        exporter.Enqueue(Untitled(1, 0, 6 * Second), null);

        Assert.Equal("Harbor_ Player_ 2026-12-13 09.05.07.mp3", exporter.Complete().Single().RelativePath);
    }

    [Fact]
    public void UntitledRecordingsCanBeLeftOut()
    {
        using var exporter = Exporter(new ExportOptions { LibraryDirectory = Library, LogPath = Log, KeepUntitled = false });

        exporter.Enqueue(Untitled(1, 0, 6 * Second), null);
        var result = exporter.Complete().Single();

        Assert.Equal(ExportOutcome.Discarded, result.Outcome);
        Assert.False(Directory.Exists(Library));
        Assert.Equal("discarded", SongRecord.ReadAll(Log).Single().Outcome);
    }

    [Fact]
    public void EverySongIsReportedOnTheWorkerThread()
    {
        using var exporter = Exporter();
        var threads = new List<string?>();
        exporter.Exported += (_, _) => threads.Add(Thread.CurrentThread.Name);

        exporter.Enqueue(Song(1, "Glass Harbor"), null);
        exporter.Enqueue(Song(2, "Low Tide Lights", start: Second * 3, end: Second * 6), null);
        exporter.Complete();

        Assert.Equal(["exporter", "exporter"], threads);
        Assert.Equal(0, exporter.Pending);
    }

    [Fact]
    public void AnAlbumsCoverIsPreparedOnce()
    {
        using var exporter = Exporter();
        byte[] cover = TestImages.Jpeg(800, 800);

        exporter.Enqueue(Song(1, "Glass Harbor"), cover);
        exporter.Enqueue(Song(2, "Low Tide Lights", start: Second * 3, end: Second * 6), [.. cover]);
        var results = exporter.Complete();

        Assert.NotNull(results[0].Cover);
        Assert.Same(results[0].Cover, results[1].Cover);
    }

    [Fact]
    public void VbrSettingsAreUsed()
    {
        using var exporter = new SongExporter(new ExportOptions { LibraryDirectory = Library, Encoder = Mp3Settings.Vbr(5) }, () => _audio);

        exporter.Enqueue(Song(1, "Glass Harbor"), null);

        Assert.Equal("Xing", Mp3Info.Read(exporter.Complete().Single().Path!).InfoTag);
    }

    [Fact]
    public void TheLogSaysHowMuchQuieterASongIs()
    {
        using var exporter = Exporter(new ExportOptions { LibraryDirectory = Library, LogPath = Log, Encoder = Mp3Settings.Cbr(320) with { QuieterDb = 6 } });

        exporter.Enqueue(Song(1, "Glass Harbor"), null);
        exporter.Complete();

        var record = SongRecord.ReadAll(Log).Single();
        Assert.Equal(6, record.QuieterDb);
        Assert.Equal("LAME 3.100, CBR 320 kbps, -q 2, 6 dB quieter", record.Encoder);
    }
}

public class SessionCoversTests
{
    [Fact]
    public void CoversAreStoredOnceAndFoundByTrack()
    {
        using var dir = new TempDir();
        var covers = new SessionCovers(dir.Path);
        byte[] image = TestImages.Jpeg(32, 32);
        string first = TrackInfo.From("Glass Harbor", "The Paper Lanterns — Night Ferries", null).Key;
        string second = TrackInfo.From("Low Tide Lights", "The Paper Lanterns — Night Ferries", null).Key;

        covers.Save(1, first, image, 32, 32);
        covers.Save(2, second, image, 32, 32);

        Assert.Single(Directory.GetFiles(dir.File(SessionCovers.Folder)));
        var loaded = SessionCovers.Load(dir.Path);
        Assert.Equal(2, loaded.Count);
        Assert.Equal(image, loaded.For(first));
        Assert.Equal(image, loaded.For(second));
        Assert.Null(loaded.For("Another\u001fTrack"));
    }

    [Fact]
    public void APhase2SessionsCoversComeFromItsSegmentsFolder()
    {
        using var dir = new TempDir();
        Directory.CreateDirectory(dir.File("segments"));
        byte[] image = TestImages.Png(16, 16);
        File.WriteAllBytes(Path.Combine(dir.Path, "segments", "001 Glass Harbor.png"), image);
        var record = new SegmentRecord { Number = 1, Title = "Glass Harbor", ArtistLine = "The Paper Lanterns — Night Ferries", CoverFile = "001 Glass Harbor.png" };
        File.WriteAllText(Path.Combine(dir.Path, "segments", SegmentRecord.FileName), record.ToJson() + "\n");

        var covers = SessionCovers.Load(dir.Path);

        Assert.Equal(image, covers.For(TrackInfo.From("Glass Harbor", "The Paper Lanterns — Night Ferries", null).Key));
    }
}
