using TrackTap.Core.Capture;
using TrackTap.Core.Monitoring;
using TrackTap.Core.Recording;
using TrackTap.Core.Storage;

namespace TrackTap.Core.Segmenting;

/// <summary>
/// Cuts a recorded session into songs offline, with the same interpreter and segmenter the recorder runs live. The
/// console's split command and the recovery of interrupted recordings use it.
/// </summary>
public static class SessionReplay
{
    /// <summary>Every packet record of a session folder, in session-frame order.</summary>
    public static List<PacketRecord> ReadPackets(string sessionDirectory)
    {
        using var reader = RecordingReader.Open(sessionDirectory);
        return reader.ReadPackets().ToList();
    }

    /// <summary>
    /// The monitor events a session kept in monitor.jsonl. A line that can't be read, such as the last one of a
    /// recording that was cut off, is skipped.
    /// </summary>
    public static List<MonitorEvent> ReadMonitorEvents(string sessionDirectory)
    {
        string path = Path.Combine(sessionDirectory, Recorder.MonitorLogFile);
        if (!File.Exists(path)) return [];
        var events = new List<MonitorEvent>();
        foreach (string line in File.ReadLines(path))
        {
            if (line.Length == 0) continue;
            try
            {
                if (MonitorEvent.FromJson(line) is { } e) events.Add(e);
            }
            catch (System.Text.Json.JsonException)
            {
                // A torn line.
            }
        }
        return events;
    }

    /// <summary>Audible losses, from the packets' stamps and the audio's level, as the writer finds them live.</summary>
    public static List<long> FindLosses(IAudioSource audio, IReadOnlyList<PacketRecord> packets)
    {
        var gaps = new GapDetector();
        var losses = new List<long>();
        var buffer = new short[4096 * CaptureFormat.Channels];
        long index = 0;
        int stream = -1;
        foreach (var p in packets)
        {
            if (p.Stream != stream) { stream = p.Stream; index = 0; }
            int n = Math.Min(p.Frames, 4096);
            int got = audio.Read(p.SessionFrame, buffer.AsSpan(0, n * CaptureFormat.Channels));
            int peak = 0;
            for (int i = 0; i < got * CaptureFormat.Channels; i++) peak = Math.Max(peak, Math.Abs((int)buffer[i]));
            var packet = new CapturePacket(p.Stream, index++, 0, p.Frames, p.Flags, p.DevicePosition, p.QpcPositionHns, p.ReceivedHns);
            if (gaps.Next(packet, p.SessionFrame, peak) is { Kind: JumpKind.AudibleLoss } jump) losses.Add(jump.SessionFrame);
        }
        return losses;
    }

    /// <summary>Runs the interpreter and segmenter over a whole recording, in time order.</summary>
    public static (List<Segment> Segments, List<string> Notes) Cut(
        IAudioSource audio, IReadOnlyList<PacketRecord> packets, IReadOnlyList<MonitorEvent> events, IReadOnlyList<long> losses,
        SegmenterOptions? options = null)
    {
        var interpreter = new TrackInterpreter();
        var segmenter = new Segmenter(audio, options ?? new SegmenterOptions());
        var notes = new List<string>();
        foreach (var packet in packets) segmenter.AddPacket(packet);
        foreach (long loss in losses) segmenter.AddLoss(loss);
        foreach (var e in events.OrderBy(e => e.Hns))
        {
            interpreter.Add(e);
            segmenter.AddRange(interpreter.Take());
        }
        interpreter.Advance(long.MaxValue);
        segmenter.AddRange(interpreter.Take());
        segmenter.Finish();
        notes.AddRange(segmenter.TakeNotes());
        return (segmenter.TakeFinished(), notes);
    }

    /// <summary>Cuts a session folder: reads its packets, monitor events and audio, and finds its losses.</summary>
    public static (List<Segment> Segments, List<string> Notes) Cut(string sessionDirectory)
    {
        using var audio = new SessionAudioSource(sessionDirectory);
        var packets = ReadPackets(sessionDirectory);
        return Cut(audio, packets, ReadMonitorEvents(sessionDirectory), FindLosses(audio, packets));
    }
}
