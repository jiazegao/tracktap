namespace TrackTap.Core.Capture;

/// <summary>A capture stream is running; no packet has arrived from it yet.</summary>
public sealed record StreamStartInfo(int Stream, int ProcessId, string ProcessName, long StartedHns, int BufferFrames, string ThreadInfo);

public enum StreamStopReason
{
    /// <summary>The controller asked the stream to stop.</summary>
    Requested,

    /// <summary>GetBuffer or the thread failed; <see cref="StreamStopInfo.Error"/> says why.</summary>
    Failed,
}

/// <summary>A capture stream has stopped; no more packets will arrive from it.</summary>
/// <param name="Detail">For a requested stop, the reason the controller gave; for a failure, the error.</param>
/// <param name="MaxWakeIntervalHns">The capture thread's longest gap between two wake-ups that had packets
/// waiting. Windows keeps only 30–40 ms of audio for a late reader, so this shows the margin.</param>
public sealed record StreamStopInfo(
    int Stream, StreamStopReason Reason, string? Detail, long StoppedHns, long Packets, long Frames, long MaxWakeIntervalHns);

/// <summary>
/// Receives a capture stream's packets. Every method is called on the capture thread, which must never wait:
/// copy what you need, queue it and return.
/// </summary>
public interface IPacketSink
{
    void OnStreamStarted(StreamStartInfo info);

    /// <summary>
    /// One packet. <paramref name="pcm"/> points into the audio engine's buffer and is valid only during the call.
    /// It is empty for SILENT packets, whose audio is zeros.
    /// </summary>
    void OnPacket(in CapturePacket packet, ReadOnlySpan<byte> pcm);

    void OnStreamStopped(StreamStopInfo info);
}

/// <summary>One process-loopback capture of one process, from Start until it stops or fails.</summary>
public interface ICaptureStream : IDisposable
{
    int Stream { get; }

    int ProcessId { get; }

    /// <summary>True while the capture thread is reading packets.</summary>
    bool IsRunning { get; }

    /// <summary>Why the stream stopped on its own, or null while it runs or after a requested stop.</summary>
    string? Failure { get; }

    /// <summary>Starts capturing and returns once packets can flow. Throws <see cref="CaptureStartException"/>.</summary>
    void Start();

    /// <summary>Stops capturing and waits for the capture thread to finish.</summary>
    /// <param name="reason">Why, for the session's log.</param>
    void Stop(string? reason = null);
}

public interface ICaptureStreamFactory
{
    ICaptureStream Create(int processId, string processName, int stream, IPacketSink sink);
}

public sealed class CaptureStartException(string message, Exception? inner = null) : Exception(message, inner);
