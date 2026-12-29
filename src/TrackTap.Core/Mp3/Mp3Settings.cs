namespace TrackTap.Core.Mp3;

public enum Mp3Mode
{
    ConstantBitrate,
    VariableBitrate,
}

/// <summary>
/// LAME's settings: constant 128 kbps by default, any MP3 bitrate from 32 to 320 kbps, or a VBR
/// level from -V 0 to -V 9. Always 44.1 kHz joint stereo. <see cref="Mp3Presets"/> names the useful ones.
/// Any of them can also make the songs quieter (<see cref="QuieterDb"/>).
/// </summary>
public sealed record Mp3Settings
{
    /// <summary>The bitrates MPEG-1 Layer III allows at 44.1 kHz, in kbps.</summary>
    public static IReadOnlyList<int> Bitrates { get; } = [32, 40, 48, 56, 64, 80, 96, 112, 128, 160, 192, 224, 256, 320];

    /// <summary>The most <see cref="QuieterDb"/> can be: a quarter of the recorded level.</summary>
    public const int MaxQuieterDb = 12;

    public static Mp3Settings Default { get; } = Cbr(128);

    /// <summary>
    /// The average bitrate of each VBR level, -V 0 to -V 9, on typical music with LAME 3.100 (Hydrogenaudio's LAME
    /// table). Real songs vary: quiet or simple ones come out smaller.
    /// </summary>
    public static IReadOnlyList<int> VbrAverageKbps { get; } = [245, 225, 190, 175, 165, 130, 115, 100, 85, 65];

    public Mp3Mode Mode { get; init; } = Mp3Mode.ConstantBitrate;

    /// <summary>For constant bitrate, in kbps.</summary>
    public int Bitrate { get; init; } = 128;

    /// <summary>For VBR: LAME's -V, 0 (best, largest) to 9.</summary>
    public int VbrQuality { get; init; } = 5;

    /// <summary>LAME's -q, 0 (slowest) to 9 (fastest). 2 is the recommended setting (same as -h).</summary>
    public int Quality { get; init; } = 2;

    /// <summary>
    /// How much quieter than the recording the MP3 is, in dB; 0 keeps the recorded level. LAME scales the samples in
    /// floating point before it encodes them, so they aren't rounded to 16 bits a second time.
    /// </summary>
    public int QuieterDb { get; init; }

    public static Mp3Settings Cbr(int kbps) => new() { Mode = Mp3Mode.ConstantBitrate, Bitrate = kbps };

    public static Mp3Settings Vbr(int quality) => new() { Mode = Mp3Mode.VariableBitrate, VbrQuality = quality };

    /// <summary>The bitrate a song averages: exact at a constant bitrate, typical for VBR, which depends on the music.</summary>
    public int ApproximateKbps => Mode == Mp3Mode.ConstantBitrate ? Bitrate : VbrAverageKbps[Math.Clamp(VbrQuality, 0, 9)];

    /// <summary>About how much a minute of audio takes, in MB (millions of bytes).</summary>
    public double MegabytesPerMinute => ApproximateKbps * 60 / 8.0 / 1000;

    /// <summary>The encoding in words: "128 kbps constant", or "VBR -V 2, about 190 kbps, 6 dB quieter".</summary>
    public string Describe() =>
        (Mode == Mp3Mode.ConstantBitrate ? $"{Bitrate} kbps constant" : $"VBR -V {VbrQuality}, about {ApproximateKbps} kbps") + VolumeText;

    private string VolumeText => QuieterDb == 0 ? "" : $", {QuieterDb} dB quieter";

    /// <summary>
    /// True if both encode the same way. Unlike record equality, it ignores the setting the mode doesn't use, and the
    /// volume, which can go with any encoding.
    /// </summary>
    public bool SameEncoding(Mp3Settings other) =>
        Mode == other.Mode && Quality == other.Quality &&
        (Mode == Mp3Mode.ConstantBitrate ? Bitrate == other.Bitrate : VbrQuality == other.VbrQuality);

    public void Validate()
    {
        if (Mode == Mp3Mode.ConstantBitrate && !Bitrates.Contains(Bitrate))
            throw new ArgumentException($"{Bitrate} kbps isn't an MP3 bitrate; use one of {string.Join(", ", Bitrates)}.");
        if (VbrQuality is < 0 or > 9) throw new ArgumentException($"VBR quality {VbrQuality} isn't between 0 and 9.");
        if (Quality is < 0 or > 9) throw new ArgumentException($"Quality {Quality} isn't between 0 and 9.");
        if (QuieterDb is < 0 or > MaxQuieterDb) throw new ArgumentException($"Songs can be made 0 to {MaxQuieterDb} dB quieter, not {QuieterDb}.");
    }

    public override string ToString() =>
        (Mode == Mp3Mode.ConstantBitrate ? $"CBR {Bitrate} kbps, -q {Quality}" : $"VBR -V {VbrQuality}, -q {Quality}") + VolumeText;
}
