using System.IO;
using System.Security.Cryptography;
using System.Text;

namespace TrackTap.App;

/// <summary>
/// One copy of the app at a time (docs/architecture.md, "Single instance and signals"): a named mutex, plus two named
/// events a second launch sets to ask the first to show its window or to exit. A --data-dir copy has its own names,
/// so a test copy can run beside the real one.
/// </summary>
public sealed class SingleInstance : IDisposable
{
    private readonly Mutex _mutex;
    private readonly EventWaitHandle _show;
    private readonly EventWaitHandle _exit;
    private readonly RegisteredWaitHandle _showWait;
    private readonly RegisteredWaitHandle _exitWait;

    private SingleInstance(Mutex mutex, EventWaitHandle show, EventWaitHandle exit, Action onShow, Action onExit)
    {
        _mutex = mutex;
        _show = show;
        _exit = exit;
        _showWait = ThreadPool.RegisterWaitForSingleObject(show, (_, _) => onShow(), null, Timeout.Infinite, executeOnlyOnce: false);
        _exitWait = ThreadPool.RegisterWaitForSingleObject(exit, (_, _) => onExit(), null, Timeout.Infinite, executeOnlyOnce: false);
    }

    /// <summary>Becomes the running copy, or returns null if another copy already is.</summary>
    /// <param name="onShow">Called on a thread-pool thread when another launch asks for the window.</param>
    /// <param name="onExit">Called on a thread-pool thread when another launch passes --exit.</param>
    public static SingleInstance? TryAcquire(string? dataDirectory, Action onShow, Action onExit)
    {
        string name = BaseName(dataDirectory);
        var mutex = new Mutex(initiallyOwned: true, name, out bool created);
        if (!created)
        {
            mutex.Dispose();
            return null;
        }
        var show = new EventWaitHandle(false, EventResetMode.AutoReset, name + ".Show");
        var exit = new EventWaitHandle(false, EventResetMode.AutoReset, name + ".Exit");
        return new SingleInstance(mutex, show, exit, onShow, onExit);
    }

    /// <summary>Whether a copy for this data folder is running (its mutex exists).</summary>
    public static bool IsRunning(string? dataDirectory)
    {
        try
        {
            if (!Mutex.TryOpenExisting(BaseName(dataDirectory), out var mutex)) return false;
            mutex.Dispose();
            return true;
        }
        catch (UnauthorizedAccessException)
        {
            return true; // it exists, though this process may not open it
        }
    }

    /// <summary>Asks the running copy to show its window, or to exit. False if no copy is running.</summary>
    public static bool Signal(string? dataDirectory, bool exit)
    {
        try
        {
            using var signal = EventWaitHandle.OpenExisting(BaseName(dataDirectory) + (exit ? ".Exit" : ".Show"));
            signal.Set();
            return true;
        }
        catch (WaitHandleCannotBeOpenedException)
        {
            return false;
        }
    }

    private static string BaseName(string? dataDirectory)
    {
        const string name = @"Local\TrackTap.App";
        if (dataDirectory is null) return name;
        string full = Path.GetFullPath(dataDirectory).TrimEnd('\\').ToLowerInvariant();
        return $"{name}.{Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(full)))[..12]}";
    }

    public void Dispose()
    {
        _showWait.Unregister(null);
        _exitWait.Unregister(null);
        _show.Dispose();
        _exit.Dispose();
        try
        {
            _mutex.ReleaseMutex();
        }
        catch (ApplicationException)
        {
            // Released from another thread than the one that took it; the process is ending anyway.
        }
        _mutex.Dispose();
    }
}
