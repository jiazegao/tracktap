using System.Runtime.InteropServices;

namespace TrackTap.Core.Capture.Interop;

/// <summary>Multimedia Class Scheduler Service: real-time scheduling for the capture thread.</summary>
internal static class Mmcss
{
    /// <summary>Registers the calling thread with the given MMCSS task, such as "Pro Audio".</summary>
    /// <returns>The handle to pass to <see cref="Revert"/>, or <see cref="IntPtr.Zero"/> if registration failed.</returns>
    public static IntPtr Register(string task, out int error)
    {
        uint taskIndex = 0;
        IntPtr handle = AvSetMmThreadCharacteristicsW(task, ref taskIndex);
        error = handle == IntPtr.Zero ? Marshal.GetLastWin32Error() : 0;
        return handle;
    }

    /// <summary>Raises the thread to critical priority within its MMCSS task (docs/architecture.md, "MMCSS priority").</summary>
    /// <returns>True if it worked; otherwise <paramref name="error"/> is the Win32 error.</returns>
    public static bool SetCriticalPriority(IntPtr handle, out int error)
    {
        bool ok = handle != IntPtr.Zero && AvSetMmThreadPriority(handle, AvrtPriority.Critical);
        error = ok ? 0 : Marshal.GetLastWin32Error();
        return ok;
    }

    public static void Revert(IntPtr handle)
    {
        if (handle != IntPtr.Zero) AvRevertMmThreadCharacteristics(handle);
    }

    private enum AvrtPriority
    {
        VeryLow = -2,
        Low = -1,
        Normal = 0,
        High = 1,
        Critical = 2,
    }

    [DllImport("avrt.dll", CharSet = CharSet.Unicode, SetLastError = true, ExactSpelling = true)]
    private static extern IntPtr AvSetMmThreadCharacteristicsW(string taskName, ref uint taskIndex);

    [DllImport("avrt.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool AvSetMmThreadPriority(IntPtr avrtHandle, AvrtPriority priority);

    [DllImport("avrt.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool AvRevertMmThreadCharacteristics(IntPtr avrtHandle);
}
