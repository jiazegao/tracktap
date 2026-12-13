namespace TrackTap.Core.Capture;

/// <summary>The AUDCLNT_BUFFERFLAGS that IAudioCaptureClient::GetBuffer reports for a packet.</summary>
[Flags]
public enum PacketFlags : ushort
{
    None = 0,

    /// <summary>AUDCLNT_BUFFERFLAGS_DATA_DISCONTINUITY. Normal on a stream's first packet; Windows does
    /// <b>not</b> set it when a late reader loses audio (measured).</summary>
    DataDiscontinuity = 0x1,

    /// <summary>AUDCLNT_BUFFERFLAGS_SILENT: the packet's audio is zeros. A paused player doesn't necessarily set it.</summary>
    Silent = 0x2,

    /// <summary>AUDCLNT_BUFFERFLAGS_TIMESTAMP_ERROR: the QPC position isn't valid.</summary>
    TimestampError = 0x4,
}

/// <summary>One packet from IAudioCaptureClient::GetBuffer.</summary>
/// <param name="Stream">The capture stream's number within the recording session (0, 1, 2, …).</param>
/// <param name="Index">Packet number within its stream.</param>
/// <param name="StreamFrame">Frames this stream delivered before this packet.</param>
/// <param name="Frames">Frames in the packet.</param>
/// <param name="Flags">The packet's buffer flags.</param>
/// <param name="DevicePosition">The engine's device position for the packet's first frame.</param>
/// <param name="QpcPositionHns">u64QPCPosition: QPC time of the packet's first frame (100 ns), or 0 if the engine gave none.</param>
/// <param name="ReceivedHns">QPC time (100 ns) when GetBuffer returned the packet.</param>
public readonly record struct CapturePacket(
    int Stream,
    long Index,
    long StreamFrame,
    int Frames,
    PacketFlags Flags,
    ulong DevicePosition,
    long QpcPositionHns,
    long ReceivedHns)
{
    public bool IsSilent => (Flags & PacketFlags.Silent) != 0;

    public bool IsDiscontinuity => (Flags & PacketFlags.DataDiscontinuity) != 0;

    /// <summary>True when the packet carries a usable QPC position.</summary>
    public bool HasTimestamp => QpcPositionHns != 0 && (Flags & PacketFlags.TimestampError) == 0;

    /// <summary>Time from the packet's QPC stamp to the moment GetBuffer returned it, in 100-ns units.</summary>
    public long DeliveryDelayHns => HasTimestamp ? ReceivedHns - QpcPositionHns : 0;
}
