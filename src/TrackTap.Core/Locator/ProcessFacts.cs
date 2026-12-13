using System.Runtime.InteropServices;

namespace TrackTap.Core.Locator;

/// <summary>What Windows says about a running process, read with the least access there is (query limited information).</summary>
public static class ProcessFacts
{
    private const uint ProcessQueryLimitedInformation = 0x1000;
    private const int ErrorInsufficientBuffer = 122;

    /// <summary>The full path of the process's executable, or null if it can't be read (the process ended, or is protected).</summary>
    public static string? ImagePath(int processId)
    {
        IntPtr handle = OpenProcess(ProcessQueryLimitedInformation, false, (uint)processId);
        if (handle == IntPtr.Zero) return null;
        try
        {
            var buffer = new char[1024];
            uint size = (uint)buffer.Length;
            return QueryFullProcessImageNameW(handle, 0, buffer, ref size) ? new string(buffer, 0, (int)size) : null;
        }
        finally
        {
            CloseHandle(handle);
        }
    }

    /// <summary>
    /// The package family name of a packaged (Store) app's process, such as "Contoso.Player_8wekyb3d8bbwe"; null for
    /// an ordinary program. Every process of a package has the same one, helper processes included.
    /// </summary>
    public static string? PackageFamilyName(int processId)
    {
        IntPtr handle = OpenProcess(ProcessQueryLimitedInformation, false, (uint)processId);
        if (handle == IntPtr.Zero) return null;
        try
        {
            uint length = 0;
            if (GetPackageFamilyName(handle, ref length, null) != ErrorInsufficientBuffer || length == 0) return null;
            var buffer = new char[length];
            if (GetPackageFamilyName(handle, ref length, buffer) != 0) return null;
            // The length counts the terminating null.
            return new string(buffer, 0, Math.Max(0, (int)length - 1));
        }
        finally
        {
            CloseHandle(handle);
        }
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr OpenProcess(uint access, [MarshalAs(UnmanagedType.Bool)] bool inherit, uint processId);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CloseHandle(IntPtr handle);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool QueryFullProcessImageNameW(IntPtr process, uint flags, [Out] char[] name, ref uint size);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetPackageFamilyName(IntPtr process, ref uint length, [Out] char[]? name);
}
