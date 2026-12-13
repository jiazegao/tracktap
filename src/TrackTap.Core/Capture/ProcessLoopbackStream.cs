using System.Runtime.InteropServices;
using TrackTap.Core.Capture.Interop;
using static TrackTap.Core.Capture.Interop.AudioConstants;

namespace TrackTap.Core.Capture;

/// <summary>
/// Windows process-loopback capture of one process tree (ActivateAudioInterfaceAsync on VAD\Process_Loopback),
/// ported from Microsoft's ApplicationLoopback sample. It captures in
/// <see cref="CaptureFormat"/>; Windows converts from the audio engine's format.
/// </summary>
/// <remarks>
/// The capture thread is MTA, runs under MMCSS ("Pro Audio", critical priority) and only hands packets to the sink, which copies them.
/// Windows keeps just 30–40 ms of process-loopback audio for a late reader and drops the rest without a
/// DATA_DISCONTINUITY flag, so nothing slow may run on this thread.
/// </remarks>
public sealed class ProcessLoopbackStream : ICaptureStream
{
    private const int WaitTimeoutMs = 100;

    private readonly IPacketSink _sink;
    private readonly string _processName;
    private readonly int _requestedBufferMs;
    private readonly ManualResetEventSlim _ready = new();
    private Thread? _thread;
    private volatile bool _stopRequested;
    private volatile string? _stopReason;
    private volatile string? _failure;
    private Exception? _startError;

    // Touched only by the capture thread.
    private long _packets;
    private long _frames;
    private long _maxWakeIntervalHns;

    public ProcessLoopbackStream(int processId, string processName, int stream, IPacketSink sink, int requestedBufferMs = 200)
    {
        ProcessId = processId;
        Stream = stream;
        _processName = processName;
        _sink = sink;
        _requestedBufferMs = requestedBufferMs;
    }

    public int Stream { get; }

    public int ProcessId { get; }

    public bool IsRunning => _thread is { IsAlive: true };

    public string? Failure => _failure;

    public void Start()
    {
        if (_thread is not null) throw new InvalidOperationException("The stream has already been started.");
        _thread = new Thread(Run) { IsBackground = true, Name = $"capture-{Stream}" };
        _thread.SetApartmentState(ApartmentState.MTA);
        _thread.Start();
        _ready.Wait();
        if (_startError is not null)
        {
            _thread.Join();
            throw new CaptureStartException($"Could not capture process {ProcessId} ({_processName}): {_startError.Message}", _startError);
        }
    }

    public void Stop(string? reason = null)
    {
        if (!_stopRequested) _stopReason = reason;
        _stopRequested = true;
        if (_thread is { } thread && thread != Thread.CurrentThread) thread.Join();
    }

    public void Dispose()
    {
        Stop();
        _ready.Dispose();
    }

    private void Run()
    {
        IAudioClient? client = null;
        IAudioCaptureClient? capture = null;
        var packetEvent = new AutoResetEvent(false);
        IntPtr mmcss = Mmcss.Register("Pro Audio", out int mmcssError);
        string threadInfo = mmcss == IntPtr.Zero ? $"normal priority (MMCSS failed, error {mmcssError})"
            : Mmcss.SetCriticalPriority(mmcss, out int priorityError) ? "MMCSS Pro Audio, critical priority"
            : $"MMCSS Pro Audio (critical priority failed, error {priorityError})";
        bool started = false;
        var reason = StreamStopReason.Requested;
        string? error = null;
        try
        {
            client = Activate(ProcessId);

            var format = new WaveFormatEx
            {
                wFormatTag = WAVE_FORMAT_PCM,
                nChannels = CaptureFormat.Channels,
                nSamplesPerSec = CaptureFormat.SampleRate,
                wBitsPerSample = CaptureFormat.BitsPerSample,
                nBlockAlign = CaptureFormat.BlockAlign,
                nAvgBytesPerSec = CaptureFormat.BytesPerSecond,
                cbSize = 0,
            };
            uint flags = AUDCLNT_STREAMFLAGS_LOOPBACK | AUDCLNT_STREAMFLAGS_EVENTCALLBACK
                       | AUDCLNT_STREAMFLAGS_AUTOCONVERTPCM | AUDCLNT_STREAMFLAGS_SRC_DEFAULT_QUALITY;
            ThrowIfFailed(client.Initialize(AUDCLNT_SHAREMODE_SHARED, flags, _requestedBufferMs * 10_000L, 0, ref format, IntPtr.Zero),
                "IAudioClient::Initialize");
            ThrowIfFailed(client.SetEventHandle(packetEvent.SafeWaitHandle.DangerousGetHandle()), "IAudioClient::SetEventHandle");

            Guid iid = IID_IAudioCaptureClient;
            ThrowIfFailed(client.GetService(ref iid, out object service), "IAudioClient::GetService(IAudioCaptureClient)");
            capture = (IAudioCaptureClient)service;

            int bufferFrames = client.GetBufferSize(out uint frames) >= 0 ? (int)frames : 0;
            ThrowIfFailed(client.Start(), "IAudioClient::Start");

            started = true;
            _sink.OnStreamStarted(new StreamStartInfo(Stream, ProcessId, _processName, QpcClock.NowHns(), bufferFrames, threadInfo));
            _ready.Set();

            error = Loop(capture, packetEvent);
            if (error is not null) reason = StreamStopReason.Failed;
            client.Stop();
        }
        catch (Exception ex)
        {
            if (started)
            {
                reason = StreamStopReason.Failed;
                error = ex.Message;
            }
            else
            {
                _startError = ex;
            }
        }
        finally
        {
            if (capture is not null) Marshal.ReleaseComObject(capture);
            if (client is not null) Marshal.ReleaseComObject(client);
            // Only now that the client is released can nothing signal the event any more.
            packetEvent.Dispose();
            Mmcss.Revert(mmcss);
            if (started)
            {
                if (reason == StreamStopReason.Failed) _failure = error ?? "the capture failed";
                string? detail = reason == StreamStopReason.Failed ? _failure : _stopReason;
                _sink.OnStreamStopped(new StreamStopInfo(Stream, reason, detail, QpcClock.NowHns(), _packets, _frames, _maxWakeIntervalHns));
            }
            _ready.Set();
        }
    }

    /// <summary>Reads packets until a stop is requested. Returns an error message if GetBuffer fails.</summary>
    private unsafe string? Loop(IAudioCaptureClient capture, AutoResetEvent packetEvent)
    {
        long lastWake = QpcClock.NowHns();
        while (!_stopRequested)
        {
            bool signalled = packetEvent.WaitOne(WaitTimeoutMs);
            long now = QpcClock.NowHns();
            if (signalled && now - lastWake > _maxWakeIntervalHns) _maxWakeIntervalHns = now - lastWake;
            lastWake = now;

            while (true)
            {
                int hr = capture.GetBuffer(out IntPtr data, out uint count, out uint bufferFlags, out ulong devicePosition, out ulong qpcPosition);
                if (hr == AUDCLNT_S_BUFFER_EMPTY) break;
                if (hr < 0) return $"IAudioCaptureClient::GetBuffer failed: {Describe(hr)}";
                if (count == 0)
                {
                    capture.ReleaseBuffer(0);
                    break;
                }

                var flags = (PacketFlags)(ushort)(bufferFlags & 0x7);
                int bytes = checked((int)count * CaptureFormat.BlockAlign);
                ReadOnlySpan<byte> pcm = (flags & PacketFlags.Silent) != 0 || data == IntPtr.Zero
                    ? ReadOnlySpan<byte>.Empty
                    : new ReadOnlySpan<byte>((void*)data, bytes);
                var packet = new CapturePacket(Stream, _packets, _frames, (int)count, flags, devicePosition, (long)qpcPosition, QpcClock.NowHns());
                try
                {
                    _sink.OnPacket(packet, pcm);
                }
                finally
                {
                    capture.ReleaseBuffer(count);
                }
                _packets++;
                _frames += count;
            }
        }
        return null;
    }

    private static IAudioClient Activate(int pid)
    {
        var activationParams = new AudioClientActivationParams
        {
            ActivationType = AUDIOCLIENT_ACTIVATION_TYPE_PROCESS_LOOPBACK,
            TargetProcessId = (uint)pid,
            ProcessLoopbackMode = PROCESS_LOOPBACK_MODE_INCLUDE_TARGET_PROCESS_TREE,
        };
        int paramsSize = Marshal.SizeOf<AudioClientActivationParams>();
        IntPtr paramsPtr = Marshal.AllocHGlobal(paramsSize);
        IntPtr variantPtr = Marshal.AllocHGlobal(Marshal.SizeOf<PropVariantBlob>());
        bool safeToFree = false;
        try
        {
            Marshal.StructureToPtr(activationParams, paramsPtr, false);
            Marshal.StructureToPtr(new PropVariantBlob { vt = VT_BLOB, cbSize = (uint)paramsSize, pBlobData = paramsPtr }, variantPtr, false);

            var handler = new ActivationCompletionHandler();
            Guid iid = IID_IAudioClient;
            int hr = NativeMethods.ActivateAudioInterfaceAsync(VirtualAudioDeviceProcessLoopback, ref iid, variantPtr, handler, out var operation);
            if (hr < 0)
            {
                safeToFree = true;
                ThrowIfFailed(hr, "ActivateAudioInterfaceAsync");
            }

            if (!handler.Completed.Wait(TimeSpan.FromSeconds(10)))
                throw new TimeoutException("Process-loopback activation did not complete within 10 s.");
            safeToFree = true;

            ThrowIfFailed(operation.GetActivateResult(out int activateHr, out object? activated), "GetActivateResult");
            ThrowIfFailed(activateHr, $"Process-loopback activation for PID {pid}");
            Marshal.ReleaseComObject(operation);
            GC.KeepAlive(handler);
            return (IAudioClient)(activated ?? throw new InvalidOperationException("Activation returned no interface."));
        }
        finally
        {
            // If activation timed out, Windows may still read the parameters, so leak them rather than free them.
            if (safeToFree)
            {
                Marshal.FreeHGlobal(paramsPtr);
                Marshal.FreeHGlobal(variantPtr);
            }
        }
    }
}

public sealed class ProcessLoopbackStreamFactory : ICaptureStreamFactory
{
    public ICaptureStream Create(int processId, string processName, int stream, IPacketSink sink) =>
        new ProcessLoopbackStream(processId, processName, stream, sink);
}
