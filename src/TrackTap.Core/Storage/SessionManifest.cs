using System.Text.Json;
using System.Text.Json.Serialization;
using TrackTap.Core.Capture;

namespace TrackTap.Core.Storage;

/// <summary>
/// A recording session's session.json: the format, times, streams, chunks and totals. Written when the session
/// starts and rewritten when it stops, so a crashed session still says what it is.
/// </summary>
public sealed class SessionManifest
{
    public const string FileName = "session.json";

    public int FormatVersion { get; set; } = 1;
    public int SampleRate { get; set; } = CaptureFormat.SampleRate;
    public int Channels { get; set; } = CaptureFormat.Channels;
    public int BitsPerSample { get; set; } = CaptureFormat.BitsPerSample;
    public string TargetProcessName { get; set; } = "";

    /// <summary>The recorded app's name for people, if it was known.</summary>
    public string? TargetDisplayName { get; set; }
    public long ChunkFrames { get; set; }
    public DateTimeOffset StartedUtc { get; set; }
    public long StartedHns { get; set; }
    public DateTimeOffset? StoppedUtc { get; set; }
    public long? StoppedHns { get; set; }

    /// <summary>True once the session stopped cleanly and the totals below are final.</summary>
    public bool Complete { get; set; }

    public long Frames { get; set; }
    public long Packets { get; set; }
    public List<StreamSummary> Streams { get; set; } = [];
    public List<ChunkSummary> Chunks { get; set; } = [];
    public CaptureTotals Totals { get; set; } = new();
    public List<string> Warnings { get; set; } = [];
    public List<string> Errors { get; set; } = [];

    public static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    /// <summary>The wall-clock time of a QPC time (100 ns) in this session.</summary>
    public DateTimeOffset TimeOf(long hns) => StartedUtc + TimeSpan.FromTicks(hns - StartedHns);

    public static SessionManifest Load(string path) =>
        JsonSerializer.Deserialize<SessionManifest>(File.ReadAllText(path), JsonOptions)
        ?? throw new InvalidDataException($"Empty session manifest: {path}");

    /// <summary>Writes to a temporary file and renames it, so a crash never leaves half a manifest.</summary>
    public void Save(string path)
    {
        string temp = path + ".tmp";
        File.WriteAllText(temp, JsonSerializer.Serialize(this, JsonOptions));
        File.Move(temp, path, overwrite: true);
    }
}

/// <summary>One capture stream: one process, from activation until it stopped.</summary>
public sealed class StreamSummary
{
    public int Stream { get; set; }
    public int ProcessId { get; set; }
    public string ProcessName { get; set; } = "";
    public long FirstFrame { get; set; }
    public long Frames { get; set; }
    public long Packets { get; set; }
    public long StartedHns { get; set; }
    public long? StoppedHns { get; set; }
    /// <summary>"requested" or "failed".</summary>
    public string? StopReason { get; set; }

    /// <summary>Why it was stopped (for example "target exited"), or the error it failed with.</summary>
    public string? StopDetail { get; set; }
    public int BufferFrames { get; set; }
    public string ThreadInfo { get; set; } = "";
    public double MaxWakeIntervalMs { get; set; }
}

public sealed class ChunkSummary
{
    public string WavFile { get; set; } = "";
    public string IndexFile { get; set; } = "";
    public long FirstFrame { get; set; }
    public long Frames { get; set; }
}

/// <summary>Counts over the whole session.</summary>
public sealed class CaptureTotals
{
    /// <summary>Packets flagged SILENT (zeros).</summary>
    public long SilentFlagPackets { get; set; }

    /// <summary>DATA_DISCONTINUITY flags, not counting each stream's first packet, where the flag is normal.</summary>
    public long DiscontinuityFlags { get; set; }

    public long TimestampErrors { get; set; }
    public long PacketsWithoutTimestamp { get; set; }

    /// <summary>Timestamp jumps next to quiet audio: normal when the target's stream starts or stops.</summary>
    public int BenignJumps { get; set; }

    /// <summary>Timestamp jumps with audio on both sides: audible audio was lost.</summary>
    public int AudibleLosses { get; set; }

    public double AudibleLossMs { get; set; }
    public int BackwardJumps { get; set; }
    public double DeliveryDelayMinMs { get; set; }
    public double DeliveryDelayMeanMs { get; set; }
    public double DeliveryDelayMaxMs { get; set; }

    /// <summary>Packets that reached GetBuffer more than <see cref="LatePacketMs"/> after their stamp, close to the 30–40 ms Windows keeps.</summary>
    public long LatePackets { get; set; }

    public const double LatePacketMs = 25;

    public CaptureTotals Clone() => (CaptureTotals)MemberwiseClone();
}
