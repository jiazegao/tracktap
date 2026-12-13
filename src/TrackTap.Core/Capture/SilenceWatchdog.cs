namespace TrackTap.Core.Capture;

/// <summary>
/// Spots capture that stays silent while the target's audio session shows signal. The ground rules say to stop and
/// tell the user when that happens, because the cause may be content protection, and never to work around it.
/// </summary>
public sealed class SilenceWatchdog
{
    /// <summary>The session's meter must be above this (−50 dBFS, linear) to count as playing.</summary>
    public const float PlayingMeterLevel = 0.00316f;

    /// <summary>A captured peak of at most this many LSB (about −84 dBFS) is silence; Windows' dither alone gives ±1.</summary>
    public const int SilentPeak = 2;

    public SilenceWatchdog(int requiredTicks = 5)
    {
        RequiredTicks = requiredTicks;
    }

    /// <summary>How many ticks in a row the condition must hold.</summary>
    public int RequiredTicks { get; }

    private int _count;
    private bool _raised;

    /// <summary>Feeds one tick's observations.</summary>
    /// <param name="sessionMeterPeak">The target session's meter peak (linear), or null if unknown.</param>
    /// <param name="capturedPeak">The largest captured sample magnitude since the last tick, or null if no packets arrived.</param>
    /// <returns>True once per episode, on the tick the condition has held <see cref="RequiredTicks"/> times in a row.</returns>
    public bool Tick(float? sessionMeterPeak, int? capturedPeak)
    {
        bool suspicious = sessionMeterPeak >= PlayingMeterLevel && capturedPeak <= SilentPeak;
        if (!suspicious)
        {
            _count = 0;
            _raised = false;
            return false;
        }
        _count++;
        if (_count < RequiredTicks || _raised) return false;
        _raised = true;
        return true;
    }

    /// <summary>Starts counting afresh, for a new stream.</summary>
    public void Reset()
    {
        _count = 0;
        _raised = false;
    }
}
