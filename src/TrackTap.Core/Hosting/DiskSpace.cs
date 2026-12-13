using System.Globalization;
using System.Runtime.InteropServices;
using TrackTap.Core.Capture;

namespace TrackTap.Core.Hosting;

/// <summary>The free space on the drive holding a folder.</summary>
/// <param name="Root">The drive or share, for messages: "D:\".</param>
public readonly record struct DriveFree(string Root, long Bytes);

public enum SpaceVerdict
{
    Ok,

    /// <summary>Recording can start, but the user should know how little room is left.</summary>
    Low,

    /// <summary>Too little room to start recording.</summary>
    TooLow,
}

/// <param name="Message">A sentence for the user, unless the verdict is <see cref="SpaceVerdict.Ok"/>.</param>
public sealed record SpaceReport(SpaceVerdict Verdict, string? Message);

/// <summary>
/// Free-space rules for recording (docs/architecture.md, "Disk space"): the raw recording takes 10.6 MB a minute, the MP3s
/// about 1–2.4 MB. Recording doesn't start, or stops by itself, before either drive fills up.
/// </summary>
public static partial class DiskSpace
{
    public const long RecordingStartMinimum = 500_000_000;
    public const long RecordingWarnBelow = 2_000_000_000;
    public const long RecordingStopBelow = 300_000_000;
    public const long LibraryStartMinimum = 100_000_000;
    public const long LibraryStopBelow = 50_000_000;

    /// <summary>Raw audio: 44.1 kHz, 16-bit stereo.</summary>
    public const double RawBytesPerMinute = CaptureFormat.BytesPerSecond * 60.0;

    /// <summary>The check before starting a recording.</summary>
    /// <param name="free">For tests: the free space of a folder's drive. Defaults to <see cref="Free"/>.</param>
    public static SpaceReport BeforeStart(string recordingsFolder, string libraryFolder, Func<string, DriveFree?>? free = null)
    {
        free ??= Free;
        var recordings = free(recordingsFolder);
        var library = free(libraryFolder);
        if (recordings is { } r && r.Bytes < RecordingStartMinimum)
            return new(SpaceVerdict.TooLow,
                $"Only {Size(r.Bytes)} is free on {r.Root}, and recording needs at least {Size(RecordingStartMinimum)} there. " +
                "Free up some space, or choose another recordings folder in Settings.");
        if (library is { } l && l.Bytes < LibraryStartMinimum)
            return new(SpaceVerdict.TooLow,
                $"Only {Size(l.Bytes)} is free on {l.Root}, and the library needs at least {Size(LibraryStartMinimum)} there. " +
                "Free up some space, or choose another library folder in Settings.");
        if (recordings is { } low && low.Bytes < RecordingWarnBelow)
        {
            double minutes = (low.Bytes - RecordingStopBelow) / RawBytesPerMinute;
            return new(SpaceVerdict.Low,
                $"Only {Size(low.Bytes)} is free on {low.Root}: enough for about {Minutes(minutes)} of recording before it stops by itself.");
        }
        return new(SpaceVerdict.Ok, null);
    }

    /// <summary>The check while recording: why recording must stop now, or null.</summary>
    public static string? WhileRecording(string recordingsFolder, string libraryFolder, Func<string, DriveFree?>? free = null)
    {
        free ??= Free;
        if (free(recordingsFolder) is { } r && r.Bytes < RecordingStopBelow)
            return $"Only {Size(r.Bytes)} is left on {r.Root}, so recording stopped to leave room for the songs.";
        if (free(libraryFolder) is { } l && l.Bytes < LibraryStopBelow)
            return $"Only {Size(l.Bytes)} is left on {l.Root}, where the songs go, so recording stopped.";
        return null;
    }

    /// <summary>
    /// The space free to this user on the drive holding <paramref name="folder"/>, which needn't exist yet: the nearest
    /// folder above it that does is asked. Null if that can't be found out (a share that is offline, say).
    /// </summary>
    public static DriveFree? Free(string folder)
    {
        try
        {
            string? path = Path.GetFullPath(folder);
            while (path is not null && !Directory.Exists(path)) path = Path.GetDirectoryName(path);
            if (path is null) return null;
            if (!GetDiskFreeSpaceEx(path, out ulong available, out _, out _)) return null;
            return new DriveFree(Path.GetPathRoot(path) ?? path, (long)Math.Min(available, long.MaxValue));
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    /// <summary>"280 MB", "1.4 GB".</summary>
    public static string Size(long bytes) => bytes >= 1_000_000_000
        ? (bytes / 1e9).ToString(bytes >= 10_000_000_000 ? "0" : "0.0", CultureInfo.InvariantCulture) + " GB"
        : Math.Max(0, bytes / 1_000_000).ToString(CultureInfo.InvariantCulture) + " MB";

    private static string Minutes(double minutes) => minutes >= 90
        ? $"{(minutes / 60).ToString("0.#", CultureInfo.InvariantCulture)} hours"
        : $"{Math.Max(0, (int)minutes)} minutes";

    [LibraryImport("kernel32.dll", EntryPoint = "GetDiskFreeSpaceExW", SetLastError = true, StringMarshalling = StringMarshalling.Utf16)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool GetDiskFreeSpaceEx(string directoryName, out ulong freeBytesAvailable, out ulong totalNumberOfBytes, out ulong totalNumberOfFreeBytes);
}
