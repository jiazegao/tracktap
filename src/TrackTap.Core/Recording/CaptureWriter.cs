using System.Buffers;
using System.Collections.Concurrent;
using System.Runtime.InteropServices;
using System.Text.Json.Nodes;
using TrackTap.Core.Capture;
using TrackTap.Core.Storage;

namespace TrackTap.Core.Recording;

/// <summary>Totals so far, for a status display. Any thread.</summary>
public sealed record CaptureStats(
    long Frames,
    long Packets,
    int Streams,
    int Chunks,
    int BenignJumps,
    int AudibleLosses,
    double AudibleLossMs,
    long DiscontinuityFlags,
    double MaxDeliveryDelayMs,
    long LatePackets)
{
    public double Seconds => Frames / (double)CaptureFormat.SampleRate;
}

/// <summary>What the writer produced, once it has finished.</summary>
internal sealed record WriterResult(
    long Frames, long Packets, List<StreamSummary> Streams, List<ChunkSummary> Chunks, CaptureTotals Totals, string? Failure);

/// <summary>
/// The writer thread. The capture thread only copies each packet into a pooled buffer and queues it; this thread
/// does everything else: chunk WAV files, the packet index, events.jsonl, levels and gap detection. One writer
/// serves a whole recording session, across streams.
/// </summary>
/// <remarks>Its events are raised on the writer thread; handlers must return quickly and must not call
/// <see cref="Complete"/>.</remarks>
internal sealed class CaptureWriter : IPacketSink, IDisposable
{
    /// <summary>Levels are published for every 50 ms of audio.</summary>
    public const long LevelBlockFrames = CaptureFormat.SampleRate / 20;

    private const long FlushIntervalHns = QpcClock.UnitsPerSecond;

    private enum ItemKind { Packet, StreamStarted, StreamStopped, Note }

    private readonly record struct Item(ItemKind Kind, CapturePacket Packet, byte[]? Buffer, int Length, object? Payload, long Hns);

    private sealed record NoteItem(string Type, JsonObject? Fields);

    private readonly BlockingCollection<Item> _queue = new(new ConcurrentQueue<Item>());
    private readonly Thread _thread;
    private readonly string _directory;
    private readonly long _chunkFrames;
    private readonly SessionEventLog _events;
    private readonly GapDetector _gaps = new();
    private readonly LevelMeter _meter = new();

    // Writer-thread state.
    private PcmWavWriter? _wav;
    private PacketIndexWriter? _index;
    private int _chunkNumber;
    private long _lastFlushHns;
    private double _delaySumMs;
    private double _delayMinMs = double.MaxValue;
    private long _delayCount;

    // Read by other threads under _statsLock; written by the writer thread under it.
    private readonly object _statsLock = new();
    private long _frames;
    private long _packets;
    private readonly List<StreamSummary> _streams = [];
    private readonly List<ChunkSummary> _chunks = [];
    private readonly CaptureTotals _totals = new();

    private int _peakSinceTake = -1;
    private long _received;
    private volatile string? _failure;
    private bool _completed;

    public CaptureWriter(string directory, long chunkFrames, SessionEventLog events)
    {
        if (chunkFrames <= 0) throw new ArgumentOutOfRangeException(nameof(chunkFrames));
        _directory = directory;
        _chunkFrames = chunkFrames;
        _events = events;
        _thread = new Thread(Run) { IsBackground = true, Name = "capture-writer" };
        _thread.Start();
    }

    /// <summary>Set once writing has failed (for example, the disk is full). Later packets are dropped.</summary>
    public string? Failure => _failure;

    public event Action<PacketRecord>? PacketWritten;

    public event Action<LevelReading>? LevelUpdated;

    public event Action<TimestampJump>? JumpDetected;

    public event Action<string>? Failed;

    /// <summary>Packets the capture threads have handed over so far. The controller watches it to spot a stalled stream.</summary>
    public long PacketsReceived => Interlocked.Read(ref _received);

    // ---- Capture thread: copy and queue, nothing else. ----

    public void OnStreamStarted(StreamStartInfo info) =>
        TryAdd(new Item(ItemKind.StreamStarted, default, null, 0, info, info.StartedHns));

    public void OnPacket(in CapturePacket packet, ReadOnlySpan<byte> pcm)
    {
        Interlocked.Increment(ref _received);
        int bytes = packet.Frames * CaptureFormat.BlockAlign;
        byte[] buffer = ArrayPool<byte>.Shared.Rent(bytes);
        var dest = buffer.AsSpan(0, bytes);
        if (pcm.Length >= bytes)
        {
            pcm[..bytes].CopyTo(dest);
        }
        else
        {
            // SILENT packets come with no data: their audio is zeros.
            pcm.CopyTo(dest);
            dest[pcm.Length..].Clear();
        }
        if (!TryAdd(new Item(ItemKind.Packet, packet, buffer, bytes, null, packet.ReceivedHns)))
            ArrayPool<byte>.Shared.Return(buffer);
    }

    public void OnStreamStopped(StreamStopInfo info) =>
        TryAdd(new Item(ItemKind.StreamStopped, default, null, 0, info, info.StoppedHns));

    // ---- Any thread. ----

    /// <summary>Queues a line for events.jsonl, so it lands in order with the audio.</summary>
    public void Note(string type, JsonObject? fields = null) =>
        TryAdd(new Item(ItemKind.Note, default, null, 0, new NoteItem(type, fields), QpcClock.NowHns()));

    /// <summary>The largest sample magnitude written since the last call, or null if no packet arrived since.</summary>
    public int? TakePeak()
    {
        int peak = Interlocked.Exchange(ref _peakSinceTake, -1);
        return peak < 0 ? null : peak;
    }

    public CaptureStats Snapshot()
    {
        lock (_statsLock)
        {
            return new CaptureStats(
                _frames, _packets, _streams.Count, _chunks.Count,
                _totals.BenignJumps, _totals.AudibleLosses, _totals.AudibleLossMs,
                _totals.DiscontinuityFlags, _totals.DeliveryDelayMaxMs, _totals.LatePackets);
        }
    }

    /// <summary>Processes everything queued, closes the files and returns the totals. Call after the last stream stopped.</summary>
    public WriterResult Complete()
    {
        if (Thread.CurrentThread == _thread)
            throw new InvalidOperationException("The recording can't be stopped from a handler of the writer's events.");
        if (!_completed)
        {
            _queue.CompleteAdding();
            _thread.Join();
            _completed = true;
        }
        lock (_statsLock)
        {
            var totals = _totals.Clone();
            totals.DeliveryDelayMinMs = _delayCount > 0 ? _delayMinMs : 0;
            totals.DeliveryDelayMeanMs = _delayCount > 0 ? _delaySumMs / _delayCount : 0;
            return new WriterResult(_frames, _packets, [.. _streams], [.. _chunks], totals, _failure);
        }
    }

    public void Dispose()
    {
        if (!_completed && Thread.CurrentThread != _thread) Complete();
        _queue.Dispose();
    }

    private bool TryAdd(in Item item)
    {
        try
        {
            return _queue.TryAdd(item);
        }
        catch (Exception ex) when (ex is InvalidOperationException or ObjectDisposedException)
        {
            return false; // the writer has completed
        }
    }

    // ---- Writer thread. ----

    private void Run()
    {
        foreach (var item in _queue.GetConsumingEnumerable())
        {
            try
            {
                if (_failure is null) Process(item);
            }
            catch (Exception ex)
            {
                Fail(ex);
            }
            finally
            {
                if (item.Buffer is not null) ArrayPool<byte>.Shared.Return(item.Buffer);
            }
        }
        try
        {
            CloseChunk();
            _events.Flush();
        }
        catch (Exception ex)
        {
            if (_failure is null) Fail(ex);
        }
    }

    private void Process(in Item item)
    {
        switch (item.Kind)
        {
            case ItemKind.Packet:
                WritePacket(item.Packet, item.Buffer.AsSpan(0, item.Length));
                break;
            case ItemKind.StreamStarted:
                StartStream((StreamStartInfo)item.Payload!);
                break;
            case ItemKind.StreamStopped:
                StopStream((StreamStopInfo)item.Payload!);
                break;
            case ItemKind.Note:
                var note = (NoteItem)item.Payload!;
                _events.Write(note.Type, item.Hns, note.Fields);
                _events.Flush();
                break;
        }
        if (item.Hns - _lastFlushHns >= FlushIntervalHns) FlushAll(item.Hns);
    }

    private void StartStream(StreamStartInfo info)
    {
        lock (_statsLock)
        {
            _streams.Add(new StreamSummary
            {
                Stream = info.Stream,
                ProcessId = info.ProcessId,
                ProcessName = info.ProcessName,
                FirstFrame = _frames,
                StartedHns = info.StartedHns,
                BufferFrames = info.BufferFrames,
                ThreadInfo = info.ThreadInfo,
            });
        }
        _events.Write("stream-started", info.StartedHns, new JsonObject
        {
            ["stream"] = info.Stream,
            ["pid"] = info.ProcessId,
            ["process"] = info.ProcessName,
            ["frame"] = _frames,
            ["bufferFrames"] = info.BufferFrames,
            ["thread"] = info.ThreadInfo,
        });
        _events.Flush();
    }

    private void StopStream(StreamStopInfo info)
    {
        lock (_statsLock)
        {
            if (FindStream(info.Stream) is { } summary)
            {
                summary.StoppedHns = info.StoppedHns;
                summary.StopReason = info.Reason == StreamStopReason.Failed ? "failed" : "requested";
                summary.StopDetail = info.Detail;
                summary.MaxWakeIntervalMs = Math.Round(info.MaxWakeIntervalHns / 1e4, 2);
            }
        }
        _events.Write("stream-stopped", info.StoppedHns, new JsonObject
        {
            ["stream"] = info.Stream,
            ["reason"] = info.Reason == StreamStopReason.Failed ? "failed" : "requested",
            ["detail"] = info.Detail,
            ["packets"] = info.Packets,
            ["frames"] = info.Frames,
            ["maxWakeMs"] = Math.Round(info.MaxWakeIntervalHns / 1e4, 2),
        });
        FlushAll(info.StoppedHns);
    }

    private void WritePacket(in CapturePacket p, ReadOnlySpan<byte> pcm)
    {
        if (_wav is null || _wav.Frames >= _chunkFrames) RollChunk(p.ReceivedHns);
        long frame = _frames;
        _wav!.Write(pcm);
        var record = new PacketRecord(frame, p.Frames, p.Flags, p.Stream, p.QpcPositionHns, p.ReceivedHns, p.DevicePosition);
        _index!.Append(record);

        int peak = _meter.Add(MemoryMarshal.Cast<byte, short>(pcm));
        RaisePeak(peak);
        var jump = _gaps.Next(p, frame, peak);
        bool discontinuity = p.IsDiscontinuity && p.Index > 0;

        lock (_statsLock)
        {
            _frames += p.Frames;
            _packets++;
            _chunks[^1].Frames += p.Frames;
            if (FindStream(p.Stream) is { } stream)
            {
                stream.Frames += p.Frames;
                stream.Packets++;
            }
            if (p.IsSilent) _totals.SilentFlagPackets++;
            if (discontinuity) _totals.DiscontinuityFlags++;
            if ((p.Flags & PacketFlags.TimestampError) != 0) _totals.TimestampErrors++;
            if (p.HasTimestamp)
            {
                double delayMs = p.DeliveryDelayHns / 1e4;
                _delaySumMs += delayMs;
                _delayCount++;
                if (delayMs < _delayMinMs) _delayMinMs = delayMs;
                if (delayMs > _totals.DeliveryDelayMaxMs) _totals.DeliveryDelayMaxMs = delayMs;
                if (delayMs > CaptureTotals.LatePacketMs) _totals.LatePackets++;
            }
            else
            {
                _totals.PacketsWithoutTimestamp++;
            }
            if (jump is { } j)
            {
                switch (j.Kind)
                {
                    case JumpKind.Benign: _totals.BenignJumps++; break;
                    case JumpKind.AudibleLoss: _totals.AudibleLosses++; _totals.AudibleLossMs += j.JumpMs; break;
                    case JumpKind.Backward: _totals.BackwardJumps++; break;
                }
            }
        }

        if (jump is { } found)
        {
            _events.Write("timestamp-jump", found.QpcHns, new JsonObject
            {
                ["stream"] = found.Stream,
                ["packet"] = found.PacketIndex,
                ["frame"] = found.SessionFrame,
                ["jumpMs"] = Math.Round(found.JumpMs, 3),
                ["kind"] = found.Kind switch { JumpKind.Benign => "benign", JumpKind.AudibleLoss => "audible-loss", _ => "backward" },
            });
            var jumpHandler = JumpDetected;
            if (jumpHandler is not null)
            {
                try { jumpHandler(found); }
                catch (Exception ex) { HandlerFailed(ex); }
            }
        }
        if (discontinuity)
        {
            _events.Write("discontinuity-flag", p.ReceivedHns, new JsonObject
            {
                ["stream"] = p.Stream,
                ["packet"] = p.Index,
                ["frame"] = frame,
            });
        }

        if (_meter.Frames >= LevelBlockFrames)
        {
            var reading = _meter.Take(p.ReceivedHns);
            var levelHandler = LevelUpdated;
            if (levelHandler is not null)
            {
                try { levelHandler(reading); }
                catch (Exception ex) { HandlerFailed(ex); }
            }
        }

        var packetHandler = PacketWritten;
        if (packetHandler is not null)
        {
            try { packetHandler(record); }
            catch (Exception ex) { HandlerFailed(ex); }
        }
    }

    private void RaisePeak(int peak)
    {
        int current = Volatile.Read(ref _peakSinceTake);
        while (peak > current)
        {
            int seen = Interlocked.CompareExchange(ref _peakSinceTake, peak, current);
            if (seen == current) break;
            current = seen;
        }
    }

    private StreamSummary? FindStream(int stream)
    {
        // Streams are few and the newest is almost always the one asked for.
        for (int i = _streams.Count - 1; i >= 0; i--)
            if (_streams[i].Stream == stream) return _streams[i];
        return null;
    }

    private void RollChunk(long hns)
    {
        CloseChunk();
        _chunkNumber++;
        string name = $"chunk-{_chunkNumber:D4}";
        _wav = new PcmWavWriter(Path.Combine(_directory, name + ".wav"));
        _index = new PacketIndexWriter(Path.Combine(_directory, name + ".idx"), _frames);
        lock (_statsLock)
        {
            _chunks.Add(new ChunkSummary { WavFile = name + ".wav", IndexFile = name + ".idx", FirstFrame = _frames });
        }
        _events.Write("chunk-opened", hns, new JsonObject
        {
            ["chunk"] = _chunkNumber,
            ["wav"] = name + ".wav",
            ["frame"] = _frames,
        });
    }

    private void CloseChunk()
    {
        _wav?.Dispose();
        _wav = null;
        _index?.Dispose();
        _index = null;
    }

    private void FlushAll(long hns)
    {
        _wav?.Flush();
        _index?.Flush();
        _events.Flush();
        _lastFlushHns = hns;
    }

    private void Fail(Exception ex)
    {
        string message = $"Writing the recording failed: {ex.Message}";
        _failure = message;
        try
        {
            _events.Write("error", QpcClock.NowHns(), new JsonObject { ["message"] = message });
            _events.Flush();
        }
        catch (Exception)
        {
            // The event log may be on the same full disk.
        }
        var handler = Failed;
        if (handler is not null)
        {
            try { handler(message); }
            catch (Exception handlerError) { HandlerFailed(handlerError); }
        }
    }

    private void HandlerFailed(Exception ex)
    {
        try
        {
            _events.Write("error", QpcClock.NowHns(), new JsonObject { ["message"] = $"An event handler threw: {ex.Message}" });
        }
        catch (Exception)
        {
            // Nothing more to do.
        }
    }
}
