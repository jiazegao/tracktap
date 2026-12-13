namespace TrackTap.Core.Capture;

public enum JumpKind
{
    /// <summary>Next to quiet audio: the normal jump when the target's stream starts or stops, or a loss of silence only.</summary>
    Benign,

    /// <summary>Audio on both sides: audible audio was lost.</summary>
    AudibleLoss,

    /// <summary>The packet starts before the previous one ended. Never seen in testing.</summary>
    Backward,
}

/// <summary>A packet that doesn't start where its stream's previous packet ended, by the packets' QPC stamps.</summary>
/// <param name="SessionFrame">Session frame of the first frame after the jump.</param>
/// <param name="QpcHns">QPC stamp of the packet after the jump.</param>
/// <param name="JumpHns">How far that stamp is from where the previous packet ended (100 ns); negative for <see cref="JumpKind.Backward"/>.</param>
public readonly record struct TimestampJump(int Stream, long PacketIndex, long SessionFrame, long QpcHns, long JumpHns, JumpKind Kind)
{
    public double JumpMs => JumpHns / 1e4;
}

/// <summary>
/// Detects lost audio from packet timestamps. Windows drops process-loopback audio without a DATA_DISCONTINUITY
/// flag when the reader falls 30–40 ms behind, so a jump in the packets' QPC stamps is the only reliable sign.
/// Packets from different streams are never compared.
/// </summary>
public sealed class GapDetector
{
    /// <summary>A difference of more than 2 ms is a jump.</summary>
    public const long DefaultThresholdHns = 20_000;

    /// <summary>A packet whose peak is at most this (about −60 dBFS) counts as quiet.</summary>
    public const int QuietPeak = 32;

    private readonly long _thresholdHns;
    private int _stream = -1;
    private bool _hasPrevious;
    private long _expectedHns;
    private bool _previousQuiet;

    public GapDetector(long thresholdHns = DefaultThresholdHns)
    {
        _thresholdHns = thresholdHns;
    }

    public static bool IsQuiet(int peak) => peak <= QuietPeak;

    /// <summary>Checks one packet against the previous packet of the same stream. Call for every packet, in order.</summary>
    /// <param name="sessionFrame">Session frame of the packet's first frame.</param>
    /// <param name="peak">The packet's peak sample magnitude over both channels (0–32768).</param>
    public TimestampJump? Next(in CapturePacket packet, long sessionFrame, int peak)
    {
        if (packet.Stream != _stream)
        {
            _stream = packet.Stream;
            _hasPrevious = false;
        }

        bool quiet = IsQuiet(peak);
        TimestampJump? jump = null;
        if (packet.HasTimestamp)
        {
            if (_hasPrevious)
            {
                long delta = packet.QpcPositionHns - _expectedHns;
                JumpKind? kind = delta > _thresholdHns ? (_previousQuiet || quiet ? JumpKind.Benign : JumpKind.AudibleLoss)
                               : delta < -_thresholdHns ? JumpKind.Backward
                               : null;
                if (kind is { } k)
                    jump = new TimestampJump(packet.Stream, packet.Index, sessionFrame, packet.QpcPositionHns, delta, k);
            }
            _expectedHns = packet.QpcPositionHns + CaptureFormat.FramesToHns(packet.Frames);
            _hasPrevious = true;
        }
        else
        {
            // Without a stamp there's nothing to compare the next packet with.
            _hasPrevious = false;
        }
        _previousQuiet = quiet;
        return jump;
    }
}
