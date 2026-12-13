using TrackTap.Core.Capture;
using TrackTap.Core.Locator;

namespace TrackTap.Core.Hosting;

public enum CheckState
{
    /// <summary>Measured, and right.</summary>
    Ok,

    /// <summary>Measured, and needs changing.</summary>
    Warning,

    /// <summary>Can't be measured now (the app isn't playing); the user checks it.</summary>
    Unknown,

    /// <summary>Nothing to do; shown for information.</summary>
    Info,
}

/// <summary>One setting of the pre-flight checklist.</summary>
/// <param name="Measured">True if <see cref="Checklist.Measure"/> checks it.</param>
public sealed record ChecklistItem(string Name, string Setting, string Why, bool Measured = false, bool InfoOnly = false);

/// <summary>What can be seen of the chosen app's audio right now.</summary>
/// <param name="Running">A process of the chosen app exists.</param>
/// <param name="Session">Its audio session (the active one if there is one).</param>
public sealed record ChecklistMeasurement(bool Running, AudioSessionInfo? Session);

/// <summary>
/// The pre-flight checklist (docs/architecture.md, "Checklist"): the settings that keep a recording a faithful copy
/// of what the app plays. Most are the player's own, under whatever names it gives them. Two can be measured: the
/// app's volume in the Windows mixer, and its device's format.
/// </summary>
public static class Checklist
{
    public const string MixerVolume = "The app in the Windows volume mixer";
    public const string DeviceFormat = "Output device format";

    public static IReadOnlyList<ChecklistItem> Items { get; } =
    [
        new("Crossfade", "Off", "Otherwise songs overlap and can't be split cleanly."),
        new("Volume levelling (normalization)", "Off", "Keeps each song's own level."),
        new("Equalizer and sound effects", "Off", "They change the audio."),
        new("Streaming quality", "High", "A recording can't be better than what the app plays. Rates above 44.1 kHz gain nothing: they are converted down."),
        new("The app's own volume", "Maximum", "It scales the recording."),
        new(MixerVolume, "100%", "The per-app volume scales the recording: half volume records 6 dB quieter.", Measured: true),
        new(DeviceFormat, "44.1 kHz if possible",
            "At another rate Windows converts 44.1 kHz audio to the device's rate and back.", Measured: true),
        new("Speaker volume and mute", "Anything", "The recording doesn't depend on them, so you can mute the speakers.", InfoOnly: true),
    ];

    /// <summary>Scans for the chosen app's processes and session. Call from an MTA thread (the thread pool), never the UI thread.</summary>
    public static ChecklistMeasurement Measure(ITargetScanner scanner)
    {
        var scan = scanner.Scan();
        if (scan.Candidates.Count == 0) return new ChecklistMeasurement(false, null);
        var session = scan.Sessions.OrderByDescending(s => s.State).FirstOrDefault();
        return new ChecklistMeasurement(true, session);
    }

    /// <summary>The verdict on the mixer volume, in words for the checklist.</summary>
    /// <param name="app">The chosen app's name, or "" when none is chosen yet.</param>
    public static (CheckState State, string Text) MixerVerdict(ChecklistMeasurement m, string app)
    {
        if (app.Length == 0) return (CheckState.Unknown, "Choose the app to record first; then this can be checked.");
        if (!m.Running) return (CheckState.Unknown, $"{app} isn't running, so this can't be checked yet.");
        if (m.Session is not { } s) return (CheckState.Unknown, $"Play something in {app} to check this.");
        if (s.Muted || s.Volume <= 0) return (CheckState.Warning, $"{app} is muted in the Windows volume mixer: unmute it, or the recording is silent.");
        if (s.Volume < 0.995f) return (CheckState.Warning, $"{app} is at {s.Volume * 100:F0}% in the Windows volume mixer: set it to 100%.");
        return (CheckState.Ok, $"{app} is at 100% in the Windows volume mixer.");
    }

    /// <summary>The verdict on the output device's format, in words for the checklist.</summary>
    /// <param name="app">The chosen app's name, or "" when none is chosen yet.</param>
    public static (CheckState State, string Text) DeviceVerdict(ChecklistMeasurement m, string app)
    {
        if (app.Length == 0) return (CheckState.Unknown, "Choose the app to record first; then this can be checked.");
        if (!m.Running || m.Session is not { } s) return (CheckState.Unknown, $"Play something in {app} to see which device it uses.");
        if (s.DeviceFormat is not { } format) return (CheckState.Unknown, $"{app} plays on {s.DeviceName}; its format couldn't be read.");
        if (format.SampleRate == CaptureFormat.SampleRate) return (CheckState.Ok, $"{app} plays on {s.DeviceName} at 44.1 kHz.");
        return (CheckState.Warning,
            $"{app} plays on {s.DeviceName} at {format.SampleRate / 1000.0:0.#} kHz, so Windows converts its audio to that rate and back. " +
            $"If the device offers 44.1 kHz, choose it in Sound settings › the device › Output settings › Format, then restart {app}.");
    }
}
