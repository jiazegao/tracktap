using System.Buffers.Binary;
using TrackTap.Core.Capture;
using TrackTap.Core.Hosting;
using TrackTap.Core.Library;
using TrackTap.Core.Monitoring;
using TrackTap.Core.Recording;
using TrackTap.Core.Segmenting;
using TrackTap.Core.Storage;

namespace TrackTap.Tests;

public class DiskSpaceTests
{
    private static Func<string, DriveFree?> Drives(long recordings, long library, bool sameDrive = false) => folder =>
        folder.StartsWith(@"D:\rec", StringComparison.Ordinal) ? new DriveFree(@"D:\", recordings)
        : new DriveFree(sameDrive ? @"D:\" : @"E:\", library);

    [Fact]
    public void RefusesToStartWithTooLittleRoomForTheRecording()
    {
        var report = DiskSpace.BeforeStart(@"D:\rec", @"E:\lib", Drives(400_000_000, 50_000_000_000));
        Assert.Equal(SpaceVerdict.TooLow, report.Verdict);
        Assert.Contains("Only 400 MB is free on D:\\", report.Message);
        Assert.Contains("recordings folder", report.Message);
    }

    [Fact]
    public void RefusesToStartWithTooLittleRoomForTheLibrary()
    {
        var report = DiskSpace.BeforeStart(@"D:\rec", @"E:\lib", Drives(50_000_000_000, 80_000_000));
        Assert.Equal(SpaceVerdict.TooLow, report.Verdict);
        Assert.Contains("E:\\", report.Message);
        Assert.Contains("library folder", report.Message);
    }

    [Fact]
    public void WarnsWithTheMinutesLeft()
    {
        // (1 GB − 300 MB) / 10.584 MB a minute = 66 minutes.
        var report = DiskSpace.BeforeStart(@"D:\rec", @"D:\lib", Drives(1_000_000_000, 1_000_000_000, sameDrive: true));
        Assert.Equal(SpaceVerdict.Low, report.Verdict);
        Assert.Contains("1.0 GB is free on D:\\", report.Message);
        Assert.Contains("about 66 minutes", report.Message);

        Assert.Contains("about 2.5 hours", DiskSpace.BeforeStart(@"D:\rec", @"E:\lib", Drives(1_900_000_000, 10_000_000_000)).Message);
    }

    [Fact]
    public void PlentyOfRoomOrAnUnknownDriveIsFine()
    {
        Assert.Equal(SpaceVerdict.Ok, DiskSpace.BeforeStart(@"D:\rec", @"E:\lib", Drives(5_000_000_000, 5_000_000_000)).Verdict);
        Assert.Equal(SpaceVerdict.Ok, DiskSpace.BeforeStart(@"D:\rec", @"E:\lib", _ => null).Verdict);
        Assert.Null(DiskSpace.WhileRecording(@"D:\rec", @"E:\lib", _ => null));
    }

    [Fact]
    public void StopsWhileRecordingBelowTheThresholds()
    {
        Assert.Null(DiskSpace.WhileRecording(@"D:\rec", @"E:\lib", Drives(301_000_000, 51_000_000)));
        Assert.Contains("Only 299 MB is left on D:\\", DiskSpace.WhileRecording(@"D:\rec", @"E:\lib", Drives(299_000_000, 10_000_000_000)));
        Assert.Contains("where the songs go", DiskSpace.WhileRecording(@"D:\rec", @"E:\lib", Drives(10_000_000_000, 49_000_000)));
    }

    [Fact]
    public void FreeSpaceOfAFolderThatDoesNotExistYetComesFromItsDrive()
    {
        using var dir = new TempDir();
        var free = DiskSpace.Free(Path.Combine(dir.Path, "not", "yet"));
        Assert.NotNull(free);
        Assert.True(free.Value.Bytes > 0);
        Assert.Equal(Path.GetPathRoot(dir.Path), free.Value.Root);
    }

    [Theory]
    [InlineData(280_000_000L, "280 MB")]
    [InlineData(1_400_000_000L, "1.4 GB")]
    [InlineData(12_300_000_000L, "12 GB")]
    public void SizesReadNaturally(long bytes, string text) => Assert.Equal(text, DiskSpace.Size(bytes));
}

public class FileLogPruneTests
{
    [Fact]
    public void DeletesOnlyLogsOlderThanThirtyDays()
    {
        using var dir = new TempDir();
        foreach (string name in new[] { "app-20261001.log", "app-20261112.log", "app-20261113.log", "app-20261212.log", "app-notadate.log", "other.txt" })
            File.WriteAllText(dir.File(name), "x");
        var log = new FileLog(dir.Path, () => new DateTime(2026, 12, 12, 9, 0, 0));

        Assert.Equal(1, log.Prune(days: 30));
        Assert.False(File.Exists(dir.File("app-20261001.log")));
        Assert.All(new[] { "app-20261112.log", "app-20261113.log", "app-20261212.log", "app-notadate.log", "other.txt" },
            name => Assert.True(File.Exists(dir.File(name)), name));
    }
}

/// <summary>
/// A recording that "crashed": three songs of tone, the third cut off, written by the real capture writer, with an
/// SMTC monitor log shaped like a real player's, and a session.json without a stop time.
/// </summary>
public class SessionRecoveryTests : IDisposable
{
    private const long T0 = 60_000_000_000;
    private const int Rate = CaptureFormat.SampleRate;
    private static readonly DateTimeOffset Started = new(2026, 12, 12, 8, 0, 0, TimeSpan.Zero);
    private readonly TempDir _dir = new();

    private static long At(double seconds) => T0 + (long)Math.Round(seconds * 1e7);

    private string Session(string name = "20261212-080000") => _dir.File(name);

    public void Dispose() => _dir.Dispose();

    /// <summary>1 s of silence, tone A (10 s), tone B (10 s), then 3 s of tone C before the "crash".</summary>
    private string WriteCrashedSession(string name = "20261212-080000", bool withMonitor = true, DateTimeOffset? started = null)
    {
        string dir = Session(name);
        Directory.CreateDirectory(dir);
        new SessionManifest
        {
            TargetProcessName = "Player.exe",
            ChunkFrames = 10 * Rate,
            StartedUtc = started ?? Started,
            StartedHns = T0,
        }.Save(Path.Combine(dir, SessionManifest.FileName));

        double[] tones = [0, 440, 660, 880];
        double[] starts = [0, 1, 11, 21];
        using (var events = new SessionEventLog(Path.Combine(dir, SessionEventLog.FileName)))
        using (var writer = new CaptureWriter(dir, 10 * Rate, events))
        {
            writer.OnStreamStarted(new StreamStartInfo(0, 4242, "Player.exe", T0, 441, "test"));
            long packets = 24 * 100;
            for (long i = 0; i < packets; i++)
            {
                double t = i / 100.0;
                int song = Array.FindLastIndex(starts, s => s <= t);
                writer.OnPacket(Packets.Make(0, i, T0), Tone(i * 441, 441, tones[song]));
            }
            writer.Complete();
        }

        // A crash leaves the last chunk's header with old sizes; the reader goes by the file's length.
        string last = Directory.GetFiles(dir, "chunk-*.wav").Order(StringComparer.Ordinal).Last();
        using (var file = new FileStream(last, FileMode.Open, FileAccess.Write))
        {
            file.Position = 40;
            file.Write(new byte[4]);
        }

        if (withMonitor)
        {
            MonitorEvent[] monitor =
            [
                new(At(0.5), MonitorEventKind.SmtcSession) { SessionPresent = true },
                new(At(0.5), MonitorEventKind.SmtcPlayback) { State = PlaybackState.Playing, IsInitial = true },
                .. Song(0.995, "Tone A"),
                .. Song(10.995, "Tone B"),
                .. Song(20.995, "Tone C"),
            ];
            File.WriteAllLines(Path.Combine(dir, Recorder.MonitorLogFile), monitor.Select(e => e.ToJson()));
        }
        return dir;
    }

    private static IEnumerable<MonitorEvent> Song(double s, string title)
    {
        const string line = "The Paper Lanterns — Night Ferries";
        yield return new MonitorEvent(At(s), MonitorEventKind.SmtcMedia) { Title = title, Artist = line };
        yield return new MonitorEvent(At(s + 0.0001), MonitorEventKind.SmtcMedia) { Title = title, Artist = line };
        yield return new MonitorEvent(At(s + 0.002), MonitorEventKind.SmtcTimeline) { Position = 0, Duration = 0, State = PlaybackState.Playing };
        yield return new MonitorEvent(At(s + 0.1), MonitorEventKind.SmtcTimeline) { Position = 0, Duration = 10, State = PlaybackState.Playing };
    }

    private static byte[] Tone(long firstFrame, int frames, double hz)
    {
        var bytes = new byte[frames * CaptureFormat.BlockAlign];
        for (int i = 0; i < frames; i++)
        {
            short v = hz == 0 ? (short)0 : (short)Math.Round(8000 * Math.Sin(2 * Math.PI * hz * (firstFrame + i) / Rate));
            BinaryPrimitives.WriteInt16LittleEndian(bytes.AsSpan(i * 4), v);
            BinaryPrimitives.WriteInt16LittleEndian(bytes.AsSpan(i * 4 + 2), v);
        }
        return bytes;
    }

    private static void AppendSong(string dir, int number, string outcome, long first, long end)
    {
        var record = new SongRecord { Number = number, Outcome = outcome, Status = "Complete", Parts = [[first, end]], Utc = Started };
        File.AppendAllText(Path.Combine(dir, SongRecord.FileName), record.ToJson() + "\n");
    }

    private ExportOptions Export() => new() { LibraryDirectory = _dir.File("library") };

    [Fact]
    public void FindsARecordingThatNeverStopped()
    {
        string dir = WriteCrashedSession();
        AppendSong(dir, 1, "written", Rate, 11 * Rate);
        File.AppendAllText(Path.Combine(dir, SongRecord.FileName), "{\"number\":2,\"outc"); // torn by the crash

        var found = Assert.Single(SessionRecovery.Find(_dir.Path, startedBefore: Started.AddHours(1)));
        Assert.Equal(dir, found.Directory);
        Assert.Equal(Started, found.StartedUtc);
        Assert.Equal(24, found.Seconds, precision: 2);
        Assert.Equal(1, found.SongsSaved);
        Assert.True(found.HasTracks);
    }

    [Fact]
    public void LeavesOutStoppedRecoveredNewAndEmptySessions()
    {
        WriteCrashedSession("stopped");
        var stopped = SessionManifest.Load(Path.Combine(Session("stopped"), SessionManifest.FileName));
        stopped.StoppedUtc = Started.AddMinutes(1);
        stopped.Save(Path.Combine(Session("stopped"), SessionManifest.FileName));

        WriteCrashedSession("recovered");
        new RecoveryMarker { Action = "discarded" }.Save(Session("recovered"));

        WriteCrashedSession("running", started: Started.AddHours(2)); // started after the app did

        Directory.CreateDirectory(Session("no-audio"));
        new SessionManifest { StartedUtc = Started }.Save(Path.Combine(Session("no-audio"), SessionManifest.FileName));

        Directory.CreateDirectory(Session("not-a-session"));

        Assert.Empty(SessionRecovery.Find(_dir.Path, startedBefore: Started.AddHours(1)));
        Assert.Empty(SessionRecovery.Find(_dir.File("missing"), startedBefore: Started.AddHours(1)));
    }

    [Fact]
    public void ASessionWhoseAppNamedNoTrackHasNoTracks()
    {
        string dir = WriteCrashedSession(withMonitor: false);
        Assert.False(Assert.Single(SessionRecovery.Find(_dir.Path, Started.AddHours(1))).HasTracks);

        // A media session that showed nothing: an entry without a title.
        File.WriteAllText(Path.Combine(dir, Recorder.MonitorLogFile),
            new MonitorEvent(At(0.5), MonitorEventKind.SmtcMedia) { Title = "", Artist = "" }.ToJson() + "\n");
        Assert.False(Assert.Single(SessionRecovery.Find(_dir.Path, Started.AddHours(1))).HasTracks);

        // A title alone is a track: a web video, say.
        File.AppendAllText(Path.Combine(dir, Recorder.MonitorLogFile),
            new MonitorEvent(At(1), MonitorEventKind.SmtcMedia) { Title = "How Lighthouses Work", Artist = "" }.ToJson() + "\n");
        Assert.True(Assert.Single(SessionRecovery.Find(_dir.Path, Started.AddHours(1))).HasTracks);
    }

    [Fact]
    public void ASessionWithoutTrackNamesIsSavedAsAnUntitledRecording()
    {
        // 23 s of tones and no monitor log: one stretch of sound, named after the app that was recorded and dated by
        // that session's clock, not by today's.
        string dir = WriteCrashedSession(withMonitor: false);

        var result = SessionRecovery.Recover(dir, Export(), keepRawAudio: false);

        var recording = Assert.Single(result.Songs);
        Assert.Equal(ExportOutcome.Written, recording.Outcome);
        Assert.Equal(SegmentStatus.Untitled, recording.Segment.Status);
        Assert.InRange(recording.Segment.Seconds, 23.0, 23.2);
        string stamp = Started.AddSeconds(0.9).ToLocalTime().ToString("yyyy-MM-dd HH.mm.ss", System.Globalization.CultureInfo.InvariantCulture);
        Assert.Equal(Path.Combine("Player", $"Player {stamp}.mp3"), recording.RelativePath);
        Assert.True(result.RawAudioDeleted);
    }

    [Fact]
    public void TheAppsNameInTheSessionNamesItsUntitledRecordings()
    {
        Assert.Equal("Harbor Player", SessionRecovery.UntitledName(new SessionManifest { TargetProcessName = "HarborPlayer.exe", TargetDisplayName = "Harbor Player" }));
        Assert.Equal("HarborPlayer", SessionRecovery.UntitledName(new SessionManifest { TargetProcessName = "HarborPlayer.exe" }));
        Assert.Null(SessionRecovery.UntitledName(new SessionManifest()));
    }

    [Fact]
    public void SavesTheSongsNotSavedBeforeTheCrash()
    {
        string dir = WriteCrashedSession();
        AppendSong(dir, 1, "written", Rate, 11 * Rate);         // song A was saved live
        AppendSong(dir, 2, "failed", 11 * Rate, 21 * Rate);     // song B failed live, so it is tried again
        var saved = new List<ExportResult>();

        var result = SessionRecovery.Recover(dir, Export(), keepRawAudio: false, saved.Add);

        Assert.Equal(1, result.Skipped);
        Assert.Equal(["Tone B", "Tone C"], result.Songs.Select(s => s.Segment.Track!.Title));
        Assert.Equal(2, result.Written);
        Assert.Equal(SegmentStatus.Complete, result.Songs[0].Segment.Status);
        Assert.Equal(SegmentStatus.Incomplete, result.Songs[1].Segment.Status); // cut off by the crash
        Assert.Equal(1, result.Complete);
        Assert.Equal(2, saved.Count);
        Assert.All(result.Songs, s => Assert.True(File.Exists(s.Path), s.Path));
        Assert.InRange(result.Songs[0].Segment.Seconds, 9.98, 10.02);

        var songs = File.ReadAllLines(Path.Combine(dir, SongRecord.FileName));
        Assert.Equal(4, songs.Length); // A and the failed B from before, then B and C
        Assert.True(result.RawAudioDeleted);
        Assert.Empty(Directory.GetFiles(dir, "chunk-*"));
        Assert.True(File.Exists(Path.Combine(dir, SessionManifest.FileName)));

        var marker = RecoveryMarker.Load(dir)!;
        Assert.Equal("saved", marker.Action);
        Assert.Equal(2, marker.Written);
        Assert.Equal(1, marker.Skipped);
        Assert.Empty(SessionRecovery.Find(_dir.Path, Started.AddHours(1)));
    }

    [Fact]
    public void KeepsTheRawAudioWhenAskedTo()
    {
        string dir = WriteCrashedSession();
        var result = SessionRecovery.Recover(dir, Export(), keepRawAudio: true);
        Assert.Equal(3, result.Written);
        Assert.False(result.RawAudioDeleted);
        Assert.NotEmpty(Directory.GetFiles(dir, "chunk-*.wav"));
    }

    [Fact]
    public void DiscardingMarksTheSessionAndDeletesItsAudio()
    {
        string dir = WriteCrashedSession();
        Assert.True(SessionRecovery.Discard(dir, keepRawAudio: false));
        Assert.Empty(Directory.GetFiles(dir, "chunk-*"));
        Assert.Equal("discarded", RecoveryMarker.Load(dir)!.Action);
        Assert.Empty(SessionRecovery.Find(_dir.Path, Started.AddHours(1)));
    }

    [Theory]
    [InlineData(0, 100, 0, 100, true)]
    [InlineData(0, 100, 40, 140, true)]      // 60 of 100 overlap
    [InlineData(0, 100, 60, 160, false)]     // 40 of 100
    [InlineData(0, 1000, 450, 550, true)]    // all of the shorter one
    [InlineData(0, 100, 100, 200, false)]    // touching
    public void TheSameSongOverlapsByHalfTheShorter(long a0, long a1, long b0, long b1, bool same) =>
        Assert.Equal(same, SessionRecovery.SameSong(new FrameRange(a0, a1), new FrameRange(b0, b1)));
}
