using System.Runtime.InteropServices;

namespace TrackTap.Core.Capture.Interop;

// Hand-written declarations for process-loopback capture, ported from Microsoft's ApplicationLoopback sample
// (Windows-classic-samples/Samples/ApplicationLoopback). Only what the engine needs is declared.

internal static class AudioConstants
{
    /// <summary>VIRTUAL_AUDIO_DEVICE_PROCESS_LOOPBACK from audioclientactivationparams.h.</summary>
    public const string VirtualAudioDeviceProcessLoopback = "VAD\\Process_Loopback";

    public static readonly Guid IID_IAudioClient = new("1CB9AD4C-DBFA-4C32-B178-C2F568A703B2");
    public static readonly Guid IID_IAudioCaptureClient = new("C8ADBD64-E71E-48A0-A4DE-185C395CD317");

    public const int AUDCLNT_SHAREMODE_SHARED = 0;

    public const uint AUDCLNT_STREAMFLAGS_LOOPBACK = 0x00020000;
    public const uint AUDCLNT_STREAMFLAGS_EVENTCALLBACK = 0x00040000;
    public const uint AUDCLNT_STREAMFLAGS_SRC_DEFAULT_QUALITY = 0x08000000;
    public const uint AUDCLNT_STREAMFLAGS_AUTOCONVERTPCM = 0x80000000;

    public const uint AUDCLNT_BUFFERFLAGS_DATA_DISCONTINUITY = 0x1;
    public const uint AUDCLNT_BUFFERFLAGS_SILENT = 0x2;
    public const uint AUDCLNT_BUFFERFLAGS_TIMESTAMP_ERROR = 0x4;

    public const int AUDCLNT_S_BUFFER_EMPTY = 0x08890001;
    public const int AUDCLNT_E_DEVICE_INVALIDATED = unchecked((int)0x88890004);

    public const int AUDIOCLIENT_ACTIVATION_TYPE_PROCESS_LOOPBACK = 1;
    public const int PROCESS_LOOPBACK_MODE_INCLUDE_TARGET_PROCESS_TREE = 0;
    public const int PROCESS_LOOPBACK_MODE_EXCLUDE_TARGET_PROCESS_TREE = 1;

    public const ushort VT_BLOB = 65;
    public const ushort WAVE_FORMAT_PCM = 1;

    private static readonly Dictionary<int, string> Names = new()
    {
        [unchecked((int)0x80004001)] = "E_NOTIMPL",
        [unchecked((int)0x80004005)] = "E_FAIL",
        [unchecked((int)0x80070005)] = "E_ACCESSDENIED",
        [unchecked((int)0x80070057)] = "E_INVALIDARG",
        [unchecked((int)0x8000000E)] = "E_ILLEGAL_METHOD_CALL",
        [unchecked((int)0x80070490)] = "E_NOTFOUND",
        [unchecked((int)0x88890001)] = "AUDCLNT_E_NOT_INITIALIZED",
        [unchecked((int)0x88890002)] = "AUDCLNT_E_ALREADY_INITIALIZED",
        [unchecked((int)0x88890003)] = "AUDCLNT_E_WRONG_ENDPOINT_TYPE",
        [unchecked((int)0x88890004)] = "AUDCLNT_E_DEVICE_INVALIDATED",
        [unchecked((int)0x88890005)] = "AUDCLNT_E_NOT_STOPPED",
        [unchecked((int)0x88890006)] = "AUDCLNT_E_BUFFER_TOO_LARGE",
        [unchecked((int)0x88890007)] = "AUDCLNT_E_OUT_OF_ORDER",
        [unchecked((int)0x88890008)] = "AUDCLNT_E_UNSUPPORTED_FORMAT",
        [unchecked((int)0x88890009)] = "AUDCLNT_E_INVALID_SIZE",
        [unchecked((int)0x8889000A)] = "AUDCLNT_E_DEVICE_IN_USE",
        [unchecked((int)0x8889000B)] = "AUDCLNT_E_BUFFER_OPERATION_PENDING",
        [unchecked((int)0x88890010)] = "AUDCLNT_E_SERVICE_NOT_RUNNING",
        [unchecked((int)0x88890014)] = "AUDCLNT_E_EVENTHANDLE_NOT_SET",
    };

    public static string Describe(int hr) =>
        Names.TryGetValue(hr, out string? name) ? $"0x{hr:X8} ({name})" : $"0x{hr:X8}";

    public static void ThrowIfFailed(int hr, string what)
    {
        if (hr < 0) throw new COMException($"{what} failed: {Describe(hr)}", hr);
    }
}

/// <summary>AUDIOCLIENT_ACTIVATION_PARAMS with its union flattened to AUDIOCLIENT_PROCESS_LOOPBACK_PARAMS (12 bytes).</summary>
[StructLayout(LayoutKind.Sequential)]
internal struct AudioClientActivationParams
{
    public int ActivationType;
    public uint TargetProcessId;
    public int ProcessLoopbackMode;
}

/// <summary>
/// A PROPVARIANT holding a VT_BLOB. On x64: vt at 0, three reserved WORDs, BLOB.cbSize at 8, padding,
/// BLOB.pBlobData at 16; 24 bytes in all, the same as the real PROPVARIANT.
/// </summary>
[StructLayout(LayoutKind.Sequential)]
internal struct PropVariantBlob
{
    public ushort vt;
    public ushort wReserved1;
    public ushort wReserved2;
    public ushort wReserved3;
    public uint cbSize;
    public IntPtr pBlobData;
}

[StructLayout(LayoutKind.Sequential, Pack = 2)]
internal struct WaveFormatEx
{
    public ushort wFormatTag;
    public ushort nChannels;
    public uint nSamplesPerSec;
    public uint nAvgBytesPerSec;
    public ushort nBlockAlign;
    public ushort wBitsPerSample;
    public ushort cbSize;
}

[ComImport, Guid("1CB9AD4C-DBFA-4C32-B178-C2F568A703B2"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
internal interface IAudioClient
{
    [PreserveSig] int Initialize(int shareMode, uint streamFlags, long hnsBufferDuration, long hnsPeriodicity,
        ref WaveFormatEx format, IntPtr audioSessionGuid);
    [PreserveSig] int GetBufferSize(out uint numBufferFrames);
    [PreserveSig] int GetStreamLatency(out long latency);
    [PreserveSig] int GetCurrentPadding(out uint numPaddingFrames);
    [PreserveSig] int IsFormatSupported(int shareMode, ref WaveFormatEx format, out IntPtr closestMatch);
    [PreserveSig] int GetMixFormat(out IntPtr deviceFormat);
    [PreserveSig] int GetDevicePeriod(out long defaultDevicePeriod, out long minimumDevicePeriod);
    [PreserveSig] int Start();
    [PreserveSig] int Stop();
    [PreserveSig] int Reset();
    [PreserveSig] int SetEventHandle(IntPtr eventHandle);
    [PreserveSig] int GetService(ref Guid riid, [MarshalAs(UnmanagedType.IUnknown)] out object service);
}

[ComImport, Guid("C8ADBD64-E71E-48A0-A4DE-185C395CD317"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
internal interface IAudioCaptureClient
{
    [PreserveSig] int GetBuffer(out IntPtr data, out uint numFramesToRead, out uint flags,
        out ulong devicePosition, out ulong qpcPosition);
    [PreserveSig] int ReleaseBuffer(uint numFramesRead);
    [PreserveSig] int GetNextPacketSize(out uint numFramesInNextPacket);
}

[ComImport, Guid("72A22D78-CDE4-431D-B8CC-843A71199B6D"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
internal interface IActivateAudioInterfaceAsyncOperation
{
    [PreserveSig] int GetActivateResult(out int activateResult,
        [MarshalAs(UnmanagedType.IUnknown)] out object? activatedInterface);
}

[ComImport, Guid("41D949AB-9862-444A-80F6-C261334DA5EB"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
internal interface IActivateAudioInterfaceCompletionHandler
{
    void ActivateCompleted(IActivateAudioInterfaceAsyncOperation activateOperation);
}

/// <summary>Marker interface: ActivateAudioInterfaceAsync rejects completion handlers that aren't agile.</summary>
[ComImport, Guid("94EA2B94-E9CC-49E0-C0FF-EE64CA8F5B90"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
internal interface IAgileObject
{
}

[ComVisible(true)]
internal sealed class ActivationCompletionHandler : IActivateAudioInterfaceCompletionHandler, IAgileObject
{
    public ManualResetEventSlim Completed { get; } = new();

    public void ActivateCompleted(IActivateAudioInterfaceAsyncOperation activateOperation) => Completed.Set();
}

internal static class NativeMethods
{
    [DllImport("Mmdevapi.dll", ExactSpelling = true)]
    public static extern int ActivateAudioInterfaceAsync(
        [MarshalAs(UnmanagedType.LPWStr)] string deviceInterfacePath,
        ref Guid riid,
        IntPtr activationParams,
        IActivateAudioInterfaceCompletionHandler completionHandler,
        out IActivateAudioInterfaceAsyncOperation activationOperation);
}
