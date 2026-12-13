using System.Text.Json;
using System.Text.Json.Serialization;

namespace TrackTap.Core.Monitoring;

public enum MonitorEventKind
{
    /// <summary>The app's SMTC session appeared (<see cref="MonitorEvent.SessionPresent"/> true) or went away.</summary>
    SmtcSession,

    /// <summary>SMTC MediaPropertiesChanged, with the properties read right after it.</summary>
    SmtcMedia,

    /// <summary>SMTC PlaybackInfoChanged.</summary>
    SmtcPlayback,

    /// <summary>SMTC TimelinePropertiesChanged: position (seconds, as of this event) and duration (0 = unknown).</summary>
    SmtcTimeline,
}

public enum PlaybackState
{
    Unknown,
    Closed,
    Opened,
    Changing,
    Stopped,
    Playing,
    Paused,
}

/// <summary>
/// One observation from Windows' media controls, stamped with QPC time (100 ns) when it arrived. Kept close to
/// the raw source so a session can be re-segmented offline from its monitor.jsonl.
/// </summary>
public sealed record MonitorEvent(long Hns, MonitorEventKind Kind)
{
    /// <summary>The first reading after attaching to a session: it describes what was already loaded.</summary>
    public bool IsInitial { get; init; }

    public bool? SessionPresent { get; init; }

    public string? Title { get; init; }

    /// <summary>SMTC's Artist field, as given; some players fill it with "artist — album".</summary>
    public string? Artist { get; init; }

    public string? AlbumTitle { get; init; }

    public string? AlbumArtist { get; init; }

    public PlaybackState? State { get; init; }

    /// <summary>Position in seconds as of <see cref="Hns"/>.</summary>
    public double? Position { get; init; }

    /// <summary>Duration in seconds; 0 means not known yet.</summary>
    public double? Duration { get; init; }

    public string? Detail { get; init; }

    public static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingDefault,
        Converters = { new JsonStringEnumConverter(JsonNamingPolicy.CamelCase) },
    };

    public string ToJson() => JsonSerializer.Serialize(this, JsonOptions);

    public static MonitorEvent? FromJson(string line) => JsonSerializer.Deserialize<MonitorEvent>(line, JsonOptions);
}
