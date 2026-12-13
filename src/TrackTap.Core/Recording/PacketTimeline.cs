using TrackTap.Core.Capture;
using TrackTap.Core.Storage;

namespace TrackTap.Core.Recording;

/// <summary>
/// Maps QPC times to session frames through the packets' own stamps. Between packets it
/// interpolates; it never extrapolates from the first packet, because the stamps jump when a stream starts or
/// stops. The segmenter uses it to place track events in the audio.
/// </summary>
public sealed class PacketTimeline
{
    private readonly List<PacketRecord> _packets = [];

    public int Count => _packets.Count;

    /// <summary>QPC time of the first frame held, or null when empty.</summary>
    public long? FirstHns => _packets.Count == 0 ? null : _packets[0].QpcPositionHns;

    /// <summary>Session frame of the first frame held, or null when empty.</summary>
    public long? FirstFrame => _packets.Count == 0 ? null : _packets[0].SessionFrame;

    /// <summary>QPC time just after the last frame held, or null when empty.</summary>
    public long? EndHns => _packets.Count == 0 ? null : _packets[^1].QpcPositionHns + CaptureFormat.FramesToHns(_packets[^1].Frames);

    /// <summary>Adds a packet. Packets must come in session-frame order; ones without a usable stamp are skipped.</summary>
    public void Add(in PacketRecord packet)
    {
        if (!packet.HasTimestamp) return;
        // A stamp earlier than the last one would break the search; none was ever seen.
        if (_packets.Count > 0 && packet.QpcPositionHns < _packets[^1].QpcPositionHns) return;
        _packets.Add(packet);
    }

    /// <summary>
    /// The session frame that was playing at QPC time <paramref name="hns"/>, with a fractional part. A time inside a
    /// gap between packets (lost audio, or between streams) maps to the first frame after the gap. Returns null for
    /// a time before the first packet or after the last packet's end.
    /// </summary>
    public double? FrameAt(long hns)
    {
        int i = LastStartingAtOrBefore(hns);
        if (i < 0) return null;
        var packet = _packets[i];
        double offset = (hns - packet.QpcPositionHns) / CaptureFormat.FrameHns;
        if (offset < packet.Frames) return packet.SessionFrame + offset;
        return i + 1 < _packets.Count ? _packets[i + 1].SessionFrame : null;
    }

    /// <summary>The QPC time (100 ns) of a session frame, or null if no held packet contains it.</summary>
    public long? TimeAt(long sessionFrame)
    {
        int lo = 0, hi = _packets.Count - 1;
        while (lo <= hi)
        {
            int mid = (lo + hi) >>> 1;
            var packet = _packets[mid];
            if (sessionFrame < packet.SessionFrame) hi = mid - 1;
            else if (sessionFrame >= packet.EndFrame) lo = mid + 1;
            else return packet.QpcPositionHns + CaptureFormat.FramesToHns(sessionFrame - packet.SessionFrame);
        }
        return null;
    }

    /// <summary>Forgets packets that end at or before <paramref name="sessionFrame"/>, so a long session doesn't grow without bound.</summary>
    public void TrimBefore(long sessionFrame)
    {
        int n = 0;
        while (n < _packets.Count && _packets[n].EndFrame <= sessionFrame) n++;
        if (n > 0) _packets.RemoveRange(0, n);
    }

    private int LastStartingAtOrBefore(long hns)
    {
        int lo = 0, hi = _packets.Count - 1, found = -1;
        while (lo <= hi)
        {
            int mid = (lo + hi) >>> 1;
            if (_packets[mid].QpcPositionHns <= hns)
            {
                found = mid;
                lo = mid + 1;
            }
            else
            {
                hi = mid - 1;
            }
        }
        return found;
    }
}
