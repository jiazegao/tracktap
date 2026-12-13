using System.Diagnostics;

namespace TrackTap.Core;

/// <summary>
/// The engine's one timebase: QPC (<see cref="Stopwatch.GetTimestamp"/>) in 100-ns units, which is the unit of
/// IAudioCaptureClient::GetBuffer's u64QPCPosition. Audio packets and track events stamped with it line up directly.
/// </summary>
public static class QpcClock
{
    public const long UnitsPerSecond = 10_000_000;

    public static long NowHns() => ToHns(Stopwatch.GetTimestamp());

    public static long ToHns(long qpcTicks) => (long)((Int128)qpcTicks * UnitsPerSecond / Stopwatch.Frequency);
}
