namespace TrackTap.Core.Locator;

/// <summary>An audio session's state, ordered so that a larger value is "more playing".</summary>
public enum SessionActivity
{
    /// <summary>The process has no audio session.</summary>
    None = 0,

    /// <summary>A session exists but its stream isn't running.</summary>
    Inactive = 1,

    /// <summary>The session's stream is running. Some players keep it running through pauses.</summary>
    Active = 2,
}

/// <summary>One render audio session of a candidate process.</summary>
/// <param name="Volume">The session's volume in the Windows mixer (0–1). It scales the capture.</param>
/// <param name="MeterPeak">The session's meter (IAudioMeterInformation), linear.</param>
/// <param name="DeviceFormat">The device's shared-mode format (Sound settings' "Default format"), if it could be read.</param>
/// <param name="DisplayName">The name the app gave the session for the volume mixer, if any.</param>
public sealed record AudioSessionInfo(int ProcessId, string DeviceName, SessionActivity State, float Volume, bool Muted, float MeterPeak,
    DeviceFormat? DeviceFormat = null, string? DisplayName = null);

/// <summary>An output device's shared-mode format: what Windows mixes at, and converts every stream to.</summary>
public sealed record DeviceFormat(int SampleRate, int Channels, int BitsPerSample)
{
    public override string ToString() => $"{SampleRate / 1000.0:0.#} kHz, {BitsPerSample}-bit, {Channels} channels";
}

/// <summary>A process and its start time, which tells it apart from a later process that reuses its PID.</summary>
public readonly record struct TargetIdentity(int ProcessId, DateTime? StartTimeUtc);

/// <summary>A running process with the target's name.</summary>
public sealed record ProcessCandidate(int ProcessId, DateTime? StartTimeUtc, string ProcessName)
{
    public TargetIdentity Identity => new(ProcessId, StartTimeUtc);
}

/// <summary>What one scan found: the candidate processes and their render audio sessions.</summary>
public sealed record TargetScan(IReadOnlyList<ProcessCandidate> Candidates, IReadOnlyList<AudioSessionInfo> Sessions)
{
    public static TargetScan Empty { get; } = new([], []);

    public SessionActivity ActivityOf(int processId)
    {
        var best = SessionActivity.None;
        foreach (var session in Sessions)
            if (session.ProcessId == processId && session.State > best) best = session.State;
        return best;
    }
}

/// <summary>The process being captured, with its audio session's state at the last scan.</summary>
public sealed record TargetInfo(ProcessCandidate Process, AudioSessionInfo? Session)
{
    public int ProcessId => Process.ProcessId;

    public string ProcessName => Process.ProcessName;

    public TargetIdentity Identity => Process.Identity;
}

public interface ITargetScanner
{
    TargetScan Scan();
}
