using System.Runtime.InteropServices;
using TrackTap.Core.Locator;
using TrackTap.Core.Locator.Interop;

namespace TrackTap.Tests;

/// <summary>
/// The session scan against Windows' own audio API. It only reads, and needs no sound card: without one it finds
/// nothing. xUnit's threads are MTA, as the scan requires.
/// </summary>
public class AudioSessionScannerTests
{
    /// <summary>
    /// Windows gives a process one device enumerator, and .NET one wrapper for it, however many times it is asked for.
    /// A scan that released it outright once broke every other scanner in the process: the app list stopped updating
    /// after a recording, and the recorder lost sight of its app when the checklist closed.
    /// </summary>
    [Fact]
    public void AScanLeavesTheSharedDeviceEnumeratorToItsOtherUsers()
    {
        var held = (IMMDeviceEnumerator)new MMDeviceEnumeratorComObject();
        try
        {
            new AudioSessionScanner().Scan();
            new AudioAppScanner().Scan();
            new SystemTargetScanner("svchost.exe").Scan(); // always running; without a process there is nothing to scan

            // Throws InvalidComObjectException if a scan took the wrapper away.
            Marshal.ThrowExceptionForHR(held.EnumAudioEndpoints(CoreAudioIds.eRender, CoreAudioIds.DEVICE_STATE_ACTIVE, out var devices));
            Marshal.ReleaseComObject(devices);
        }
        finally
        {
            Marshal.ReleaseComObject(held);
        }
    }

    /// <summary>The app list, the checklist and the recorder each have a scanner, and can scan at the same moment.</summary>
    [Fact]
    public async Task ScansAtTheSameTimeDoNotBreakEachOther()
    {
        await Task.WhenAll(Enumerable.Range(0, 4).Select(_ => Task.Run(() =>
        {
            var scanner = new AudioSessionScanner();
            for (int i = 0; i < 25; i++) scanner.Scan();
        })));
    }
}
