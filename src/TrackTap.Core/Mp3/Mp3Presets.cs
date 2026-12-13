namespace TrackTap.Core.Mp3;

/// <summary>A named audio quality: what the settings window and the console's --preset offer.</summary>
/// <param name="Id">The console's name for it, such as "high".</param>
public sealed record Mp3Preset(string Id, string Name, Mp3Settings Settings, string Description)
{
    /// <summary>"High: VBR -V 2, about 190 kbps".</summary>
    public string Label => $"{Name}: {Settings.Describe()}";
}

/// <summary>
/// The audio qualities worth offering, from small files to MP3's maximum. Any other constant bitrate from 32 to
/// 320 kbps, or VBR level from -V 0 to -V 9, remains available as a custom setting.
/// </summary>
/// <remarks>
/// What the app plays is the ceiling (a streaming service's own stream is often AAC at about 256 kbps): a higher
/// MP3 bitrate only loses less of it. MP3 can't go above 320 kbps, and going below 32 kbps would need a lower sample rate, which music doesn't suit.
/// </remarks>
public static class Mp3Presets
{
    public static IReadOnlyList<Mp3Preset> All { get; } =
    [
        new("small", "Small", Mp3Settings.Vbr(7), "For speech, or to fit many songs on a small player."),
        new("standard", "Standard", Mp3Settings.Cbr(128), "The default, which plays everywhere."),
        new("efficient", "Efficient", Mp3Settings.Vbr(5), "About Standard's size, and usually sounds better."),
        new("high", "High", Mp3Settings.Vbr(2), "Hydrogenaudio's listening tests rate it transparent for most music."),
        new("high-constant", "High, constant", Mp3Settings.Cbr(192), "For players that show the wrong length or seek badly in variable-bitrate files."),
        new("very-high", "Very high", Mp3Settings.Vbr(0), "LAME's best variable bitrate."),
        new("maximum", "Maximum", Mp3Settings.Cbr(320), "MP3's highest bitrate, and the largest files."),
    ];

    public static Mp3Preset Standard => All[1];

    /// <summary>The preset with this console name (any case), or null.</summary>
    public static Mp3Preset? Find(string id) => All.FirstOrDefault(p => p.Id.Equals(id, StringComparison.OrdinalIgnoreCase));

    /// <summary>The preset that encodes the way <paramref name="settings"/> do, or null for a custom setting.</summary>
    public static Mp3Preset? Matching(Mp3Settings settings) => All.FirstOrDefault(p => p.Settings.SameEncoding(settings));
}
