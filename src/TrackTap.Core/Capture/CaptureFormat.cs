namespace TrackTap.Core.Capture;

/// <summary>
/// The fixed format every capture is converted to: 44.1 kHz, 16-bit, stereo PCM. Windows converts from the
/// audio engine's format (AUTOCONVERTPCM with SRC_DEFAULT_QUALITY).
/// </summary>
public static class CaptureFormat
{
    public const int SampleRate = 44100;
    public const int Channels = 2;
    public const int BitsPerSample = 16;
    public const int BytesPerSample = BitsPerSample / 8;

    /// <summary>Bytes per frame (one sample for each channel).</summary>
    public const int BlockAlign = Channels * BytesPerSample;

    public const int BytesPerSecond = SampleRate * BlockAlign;

    /// <summary>One frame's duration in 100-ns units (226.76).</summary>
    public const double FrameHns = 1e7 / SampleRate;

    public static long FramesToHns(long frames) => (long)Math.Round(frames * FrameHns);

    public static long SecondsToFrames(double seconds) => (long)Math.Round(seconds * SampleRate);
}
