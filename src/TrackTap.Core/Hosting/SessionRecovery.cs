using System.Text.Json;
using TrackTap.Core.Capture;
using TrackTap.Core.Library;
using TrackTap.Core.Monitoring;
using TrackTap.Core.Recording;
using TrackTap.Core.Segmenting;
using TrackTap.Core.Storage;

namespace TrackTap.Core.Hosting;

/// <summary>A recording that ended without being stopped: the app or Windows went down while it ran.</summary>
/// <param name="Seconds">How much audio it holds.</param>
/// <param name="SongsSaved">Songs written before it ended.</param>
/// <param name="HasTracks">Whether the app named any track during it. Without one, only untitled recordings can come of it.</param>
public sealed record InterruptedSession(string Directory, DateTimeOffset StartedUtc, double Seconds, int SongsSaved, bool HasTracks);

/// <summary>What saving an interrupted recording's songs did.</summary>
/// <param name="Skipped">Songs that were saved before the recording ended, so weren't saved again.</param>
public sealed record RecoveryResult(string Directory, IReadOnlyList<ExportResult> Songs, int Skipped, bool RawAudioDeleted, IReadOnlyList<string> Notes)
{
    public int Written => Songs.Count(s => s.Outcome == ExportOutcome.Written);
    public int Discarded => Songs.Count(s => s.Outcome == ExportOutcome.Discarded);
    public int Failed => Songs.Count(s => s.Outcome == ExportOutcome.Failed);
    public int Complete => Songs.Count(s => s.Outcome == ExportOutcome.Written && s.Segment.Status != SegmentStatus.Incomplete);
}

/// <summary>recovery.json: what was done with an interrupted recording, so it isn't offered again.</summary>
public sealed class RecoveryMarker
{
    public const string FileName = "recovery.json";

    public DateTimeOffset Utc { get; set; }

    /// <summary>"saved" or "discarded".</summary>
    public string Action { get; set; } = "";

    public int Written { get; set; }
    public int NotKept { get; set; }
    public int Failed { get; set; }
    public int Skipped { get; set; }
    public bool RawAudioDeleted { get; set; }

    public static RecoveryMarker? Load(string sessionDirectory)
    {
        string path = Path.Combine(sessionDirectory, FileName);
        return File.Exists(path) ? JsonSerializer.Deserialize<RecoveryMarker>(File.ReadAllText(path), SessionManifest.JsonOptions) : null;
    }

    public void Save(string sessionDirectory)
    {
        string path = Path.Combine(sessionDirectory, FileName);
        File.WriteAllText(path + ".tmp", JsonSerializer.Serialize(this, SessionManifest.JsonOptions));
        File.Move(path + ".tmp", path, overwrite: true);
    }
}

/// <summary>
/// Finds recordings that ended without being stopped, and saves their songs (docs/architecture.md, "Interrupted
/// recordings"). Such a session has a session.json without a stop time; its chunks, monitor.jsonl, covers and
/// songs.jsonl are all readable, so it is cut again offline and the songs not saved before it ended are saved.
/// </summary>
public static class SessionRecovery
{
    /// <summary>
    /// The interrupted recordings in a recordings folder, oldest first: no stop time, some audio, and not yet saved or
    /// discarded. Sessions that started at or after <paramref name="startedBefore"/> are left out, so a recording
    /// that is running now is never taken for one.
    /// </summary>
    public static List<InterruptedSession> Find(string recordingsFolder, DateTimeOffset startedBefore)
    {
        var found = new List<InterruptedSession>();
        if (!Directory.Exists(recordingsFolder)) return found;
        foreach (string dir in Directory.EnumerateDirectories(recordingsFolder))
        {
            string manifestPath = Path.Combine(dir, SessionManifest.FileName);
            if (!File.Exists(manifestPath) || File.Exists(Path.Combine(dir, RecoveryMarker.FileName))) continue;
            try
            {
                var manifest = SessionManifest.Load(manifestPath);
                if (manifest.StoppedUtc is not null || manifest.StartedUtc >= startedBefore) continue;
                long bytes = Directory.EnumerateFiles(dir, "chunk-*.wav").Sum(f => Math.Max(0, new FileInfo(f).Length - WavFile.CanonicalHeaderBytes));
                if (bytes < CaptureFormat.BytesPerSecond) continue; // less than a second of audio
                found.Add(new InterruptedSession(dir, manifest.StartedUtc, bytes / (double)CaptureFormat.BytesPerSecond,
                    ReadSongs(dir).Count(r => r.Outcome == "written"), HasTracks(dir)));
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or InvalidDataException)
            {
                // Not a session this can read; leave it alone.
            }
        }
        return [.. found.OrderBy(s => s.StartedUtc)];
    }

    /// <summary>
    /// Cuts an interrupted recording again and saves the songs that weren't saved before it ended. Songs already in
    /// its songs.jsonl as written or not kept are skipped; failed ones are tried again. The new songs are appended to
    /// songs.jsonl, recovery.json is written, and the raw audio is deleted unless it is to be kept or a song failed.
    /// </summary>
    /// <param name="export">How to save the songs, with the lookup if any; its log becomes the session's songs.jsonl.</param>
    /// <param name="saved">Called on the exporter's thread as each song is saved.</param>
    public static RecoveryResult Recover(string sessionDirectory, ExportOptions export, bool keepRawAudio, Action<ExportResult>? saved = null)
    {
        string songsPath = Path.Combine(sessionDirectory, SongRecord.FileName);
        var before = ReadSongs(sessionDirectory)
            .Where(r => r.Outcome is "written" or "discarded" && r.Parts.Count > 0)
            .Select(r => new FrameRange(r.Parts[0][0], r.Parts[^1][^1]))
            .ToList();

        var manifest = SessionManifest.Load(Path.Combine(sessionDirectory, SessionManifest.FileName));
        var (segments, notes) = SessionReplay.Cut(sessionDirectory);
        var todo = segments.Where(s => !before.Any(b => SameSong(b, new FrameRange(s.FirstFrame, s.LastFrame)))).ToList();
        var covers = SessionCovers.Load(sessionDirectory);

        IReadOnlyList<ExportResult> results;
        // Untitled recordings are named after the app that was recorded then, and dated by that session's clock.
        export = export with
        {
            LogPath = songsPath,
            TimeOf = manifest.TimeOf,
            UntitledName = UntitledName(manifest) ?? export.UntitledName,
        };
        using (var exporter = new SongExporter(export, () => new SessionAudioSource(sessionDirectory)))
        {
            if (saved is not null) exporter.Exported += (_, r) => saved(r);
            foreach (var s in todo) exporter.Enqueue(s, s.Track is { } track ? covers.For(track.Key) : null);
            results = exporter.Complete();
        }

        bool deleted = !keepRawAudio && results.All(r => r.Outcome != ExportOutcome.Failed) && RawAudio.Delete(sessionDirectory);
        var result = new RecoveryResult(sessionDirectory, results, segments.Count - todo.Count, deleted, notes);
        new RecoveryMarker
        {
            Utc = DateTimeOffset.UtcNow,
            Action = "saved",
            Written = result.Written,
            NotKept = result.Discarded,
            Failed = result.Failed,
            Skipped = result.Skipped,
            RawAudioDeleted = deleted,
        }.Save(sessionDirectory);
        return result;
    }

    /// <summary>Gives up on an interrupted recording: writes recovery.json and deletes the raw audio unless it is to be kept.</summary>
    /// <returns>Whether the raw audio was deleted.</returns>
    public static bool Discard(string sessionDirectory, bool keepRawAudio)
    {
        bool deleted = !keepRawAudio && RawAudio.Delete(sessionDirectory);
        new RecoveryMarker { Utc = DateTimeOffset.UtcNow, Action = "discarded", RawAudioDeleted = deleted }.Save(sessionDirectory);
        return deleted;
    }

    /// <summary>What a session's untitled recordings are named after: the recorded app's name, or its file name without ".exe".</summary>
    public static string? UntitledName(SessionManifest manifest) =>
        !string.IsNullOrWhiteSpace(manifest.TargetDisplayName) ? manifest.TargetDisplayName.Trim()
        : !string.IsNullOrWhiteSpace(manifest.TargetProcessName) ? Locator.SystemTargetScanner.NormalizeName(manifest.TargetProcessName.Trim())
        : null;

    /// <summary>Two cuts are the same song when they overlap by at least half the shorter one.</summary>
    public static bool SameSong(FrameRange a, FrameRange b)
    {
        long overlap = Math.Min(a.End, b.End) - Math.Max(a.Start, b.Start);
        long shorter = Math.Min(a.Frames, b.Frames);
        return overlap > 0 && overlap * 2 >= shorter;
    }

    /// <summary>The session's songs.jsonl; a torn last line (the recording was cut off while writing it) is skipped.</summary>
    private static List<SongRecord> ReadSongs(string sessionDirectory)
    {
        string path = Path.Combine(sessionDirectory, SongRecord.FileName);
        var songs = new List<SongRecord>();
        if (!File.Exists(path)) return songs;
        foreach (string line in File.ReadLines(path))
        {
            if (line.Length == 0) continue;
            try
            {
                if (JsonSerializer.Deserialize<SongRecord>(line, SessionManifest.JsonOptions) is { } record) songs.Add(record);
            }
            catch (JsonException)
            {
                // A torn line.
            }
        }
        return songs;
    }

    /// <summary>Whether monitor.jsonl names any track.</summary>
    private static bool HasTracks(string sessionDirectory)
    {
        string path = Path.Combine(sessionDirectory, Recorder.MonitorLogFile);
        if (!File.Exists(path)) return false;
        foreach (string line in File.ReadLines(path))
        {
            if (line.Length == 0) continue;
            try
            {
                if (MonitorEvent.FromJson(line) is { Kind: MonitorEventKind.SmtcMedia, Title.Length: > 0 }) return true;
            }
            catch (JsonException)
            {
                // A torn line.
            }
        }
        return false;
    }
}
