using System.IO;
using System.Runtime.InteropServices;

namespace TrackTap.App;

/// <summary>Moves a file to the Recycle Bin through the Windows shell, as Explorer's Delete does.</summary>
internal static partial class RecycleBin
{
    private const uint FO_DELETE = 3;
    private const ushort FOF_SILENT = 0x0004;
    private const ushort FOF_NOCONFIRMATION = 0x0010;
    private const ushort FOF_ALLOWUNDO = 0x0040;
    private const ushort FOF_NOERRORUI = 0x0400;
    private const ushort FOF_WANTNUKEWARNING = 0x4000;

    /// <summary>
    /// Moves a file to the Recycle Bin. If it can't go there (its drive has no Recycle Bin, or it is too big for it),
    /// Windows asks before deleting it for good. False if the answer there was no.
    /// </summary>
    /// <param name="owner">The window Windows' question belongs to, or 0.</param>
    /// <exception cref="IOException">The file couldn't be moved; the message says why where Windows does.</exception>
    public static bool Send(string path, nint owner)
    {
        // pFrom is a list of full paths, each ending in a null, with one more null after the last.
        nint from = Marshal.StringToHGlobalUni(Path.GetFullPath(path) + '\0');
        try
        {
            var op = new FileOperation
            {
                Window = owner,
                Function = FO_DELETE,
                From = from,
                Flags = FOF_ALLOWUNDO | FOF_NOCONFIRMATION | FOF_WANTNUKEWARNING | FOF_NOERRORUI | FOF_SILENT,
            };
            int error = SHFileOperationW(ref op);
            if (op.AnyOperationsAborted != 0) return false;
            if (error != 0) throw new IOException(Reason(error));
            return true;
        }
        finally
        {
            Marshal.FreeHGlobal(from);
        }
    }

    // SHFileOperation returns Win32 errors, and its own DE_ codes for some failures.
    private static string Reason(int error) => error switch
    {
        32 or 33 => "It is open in another app. Close it there and try again.", // ERROR_SHARING_VIOLATION, ERROR_LOCK_VIOLATION
        5 or 0x78 => "Windows denied access to it.", // ERROR_ACCESS_DENIED, DE_ACCESSDENIEDSRC
        2 or 3 or 0x7C => "It is no longer there.", // ERROR_FILE_NOT_FOUND, ERROR_PATH_NOT_FOUND, DE_INVALIDFILES
        _ => $"Windows couldn't move it to the Recycle Bin (error 0x{error:X}).",
    };

    /// <summary>SHFILEOPSTRUCTW as 64-bit Windows lays it out; TrackTap runs only as a 64-bit process.</summary>
    [StructLayout(LayoutKind.Sequential)]
    private struct FileOperation
    {
        public nint Window;
        public uint Function;
        public nint From;
        public nint To;
        public ushort Flags;
        public int AnyOperationsAborted;
        public nint NameMappings;
        public nint ProgressTitle;
    }

    [LibraryImport("shell32.dll")]
    private static partial int SHFileOperationW(ref FileOperation op);
}
