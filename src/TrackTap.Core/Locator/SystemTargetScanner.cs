using System.Diagnostics;
using System.Runtime.InteropServices;
using TrackTap.Core.Locator.Interop;
using static TrackTap.Core.Locator.Interop.CoreAudioIds;

namespace TrackTap.Core.Locator;

/// <summary>
/// Finds running processes with the target's name (never this process) and their render audio sessions. The
/// process that plays an app's sound isn't always the one that shows its window: some apps play through a helper
/// process, so the target is the executable that owns the audio session.
/// </summary>
/// <remarks>Call from MTA threads only (the thread pool is MTA); see <see cref="AudioSessionScanner"/>.</remarks>
public sealed class SystemTargetScanner : ITargetScanner
{
    private readonly string _processName;
    private readonly Func<int, bool>? _candidateFilter;
    private readonly int _ownProcessId = Environment.ProcessId;
    private readonly AudioSessionScanner _sessions = new();

    /// <param name="processName">The executable's name, with or without ".exe".</param>
    /// <param name="candidateFilter">If set, only processes whose PID it accepts are candidates (the self-test uses
    /// it to ignore other copies of itself).</param>
    public SystemTargetScanner(string processName, Func<int, bool>? candidateFilter = null)
    {
        _processName = NormalizeName(processName);
        _candidateFilter = candidateFilter;
    }

    /// <summary>"Player.exe" → "Player", the form Process.GetProcessesByName wants.</summary>
    public static string NormalizeName(string processName) =>
        processName.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) ? processName[..^4] : processName;

    public TargetScan Scan()
    {
        var candidates = new List<ProcessCandidate>();
        foreach (var process in Process.GetProcessesByName(_processName))
        {
            using (process)
            {
                if (process.Id == _ownProcessId || _candidateFilter?.Invoke(process.Id) == false) continue;
                DateTime? started = null;
                try
                {
                    started = process.StartTime.ToUniversalTime();
                }
                catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception or NotSupportedException)
                {
                    // Exited, or not ours to query. The PID alone still identifies it.
                }
                candidates.Add(new ProcessCandidate(process.Id, started, _processName + ".exe"));
            }
        }
        if (candidates.Count == 0) return TargetScan.Empty;
        return new TargetScan(candidates, _sessions.Scan(candidates.Select(c => c.ProcessId).ToHashSet()));
    }
}

/// <summary>
/// Reads the render audio sessions on every active output device, through IAudioSessionManager2.
/// </summary>
/// <remarks>
/// Call from MTA threads only (the thread pool is MTA). Every COM object is released as soon as it's used and none is
/// kept between scans, so scanning once a second holds no handles, and a scan that fails can't break the next one.
/// </remarks>
public sealed class AudioSessionScanner
{
    private readonly Dictionary<string, string> _deviceNames = new(StringComparer.Ordinal);

    /// <summary>The sessions of the given processes, or of every process when <paramref name="processIds"/> is null.</summary>
    public List<AudioSessionInfo> Scan(HashSet<int>? processIds = null) => ScanSessions(processIds);

    private List<AudioSessionInfo> ScanSessions(HashSet<int>? processIds)
    {
        var result = new List<AudioSessionInfo>();
        // Shared with every other scan in the process (see Release), so it is made for each one: that costs 2 µs.
        var enumerator = (IMMDeviceEnumerator)new MMDeviceEnumeratorComObject();
        IMMDeviceCollection? devices = null;
        try
        {
            Marshal.ThrowExceptionForHR(enumerator.EnumAudioEndpoints(eRender, DEVICE_STATE_ACTIVE, out devices));
            Marshal.ThrowExceptionForHR(devices.GetCount(out uint count));
            for (uint i = 0; i < count; i++)
            {
                IMMDevice? device = null;
                object? manager = null;
                IAudioSessionEnumerator? sessions = null;
                try
                {
                    if (devices.Item(i, out device) < 0) continue;
                    var iid = IID_IAudioSessionManager2;
                    if (device.Activate(ref iid, CLSCTX_ALL, IntPtr.Zero, out manager) < 0) continue;
                    if (((IAudioSessionManager2)manager).GetSessionEnumerator(out sessions) < 0) continue;
                    if (sessions.GetCount(out int sessionCount) < 0) continue;
                    string? deviceName = null;
                    DeviceFormat? deviceFormat = null;
                    for (int s = 0; s < sessionCount; s++)
                    {
                        IAudioSessionControl2? control = null;
                        try
                        {
                            if (sessions.GetSession(s, out control) < 0) continue;
                            if (control.GetProcessId(out uint pid) < 0 || processIds?.Contains((int)pid) == false) continue;
                            control.GetState(out int state);
                            float volume = 1, peak = 0;
                            bool muted = false;
                            if (control is ISimpleAudioVolume simpleVolume)
                            {
                                simpleVolume.GetMasterVolume(out volume);
                                simpleVolume.GetMute(out muted);
                            }
                            if (control is IAudioMeterInformation meter) meter.GetPeakValue(out peak);
                            deviceName ??= DeviceName(device);
                            // Read every scan, not cached: the user can change it in Sound settings at any time.
                            deviceFormat ??= ReadDeviceFormat(device);
                            result.Add(new AudioSessionInfo((int)pid, deviceName, state switch
                            {
                                AudioSessionStateActive => SessionActivity.Active,
                                AudioSessionStateInactive => SessionActivity.Inactive,
                                _ => SessionActivity.None,
                            }, volume, muted, peak, deviceFormat, DisplayName(control)));
                        }
                        finally
                        {
                            Release(control);
                        }
                    }
                }
                catch (Exception ex) when (ex is COMException or InvalidCastException)
                {
                    // The device or a session went away during the scan; the next scan sees the new state.
                }
                finally
                {
                    Release(sessions);
                    Release(manager);
                    Release(device);
                }
            }
        }
        finally
        {
            Release(devices);
            Release(enumerator);
        }
        return result;
    }

    /// <summary>The name the app gave its session for the volume mixer; most apps give none.</summary>
    private static string? DisplayName(IAudioSessionControl2 control)
    {
        if (control.GetDisplayName(out IntPtr name) < 0 || name == IntPtr.Zero) return null;
        try
        {
            string? text = Marshal.PtrToStringUni(name);
            return string.IsNullOrWhiteSpace(text) ? null : text;
        }
        finally
        {
            Marshal.FreeCoTaskMem(name);
        }
    }

    /// <summary>The device's friendly name, such as "Speakers (Realtek Audio)"; read once per device.</summary>
    private string DeviceName(IMMDevice device)
    {
        if (device.GetId(out string id) < 0) return "?";
        if (_deviceNames.TryGetValue(id, out string? cached)) return cached;
        string name = id;
        IPropertyStore? store = null;
        try
        {
            if (device.OpenPropertyStore(STGM_READ, out store) >= 0)
            {
                var key = DeviceFriendlyName;
                if (store.GetValue(ref key, out var value) >= 0)
                {
                    if (value.vt == VT_LPWSTR && value.pointerValue != IntPtr.Zero)
                        name = Marshal.PtrToStringUni(value.pointerValue) ?? id;
                    Ole32.PropVariantClear(ref value);
                }
            }
        }
        finally
        {
            Release(store);
        }
        _deviceNames[id] = name;
        return name;
    }

    /// <summary>The device's shared-mode format, from PKEY_AudioEngine_DeviceFormat; null if it can't be read.</summary>
    private static DeviceFormat? ReadDeviceFormat(IMMDevice device)
    {
        IPropertyStore? store = null;
        try
        {
            if (device.OpenPropertyStore(STGM_READ, out store) < 0) return null;
            var key = AudioEngineDeviceFormat;
            if (store.GetValue(ref key, out var value) < 0) return null;
            try
            {
                if (value.vt != VT_BLOB || value.padding == IntPtr.Zero) return null;
                int size = (int)(value.pointerValue.ToInt64() & 0xFFFFFFFF);
                if (size < 16) return null;
                // WAVEFORMATEX: wFormatTag, nChannels, nSamplesPerSec, nAvgBytesPerSec, nBlockAlign, wBitsPerSample.
                int channels = Marshal.ReadInt16(value.padding, 2);
                int rate = Marshal.ReadInt32(value.padding, 4);
                int bits = Marshal.ReadInt16(value.padding, 14);
                return rate > 0 ? new DeviceFormat(rate, channels, bits) : null;
            }
            finally
            {
                Ole32.PropVariantClear(ref value);
            }
        }
        catch (COMException)
        {
            return null;
        }
        finally
        {
            Release(store);
        }
    }

    /// <summary>
    /// Gives back this scan's own reference, and no more. Windows has one device enumerator per process, and .NET one
    /// wrapper for it, so scanners share it; FinalReleaseComObject would take it from the others, for good.
    /// </summary>
    private static void Release(object? comObject)
    {
        if (comObject is not null && Marshal.IsComObject(comObject)) Marshal.ReleaseComObject(comObject);
    }
}
