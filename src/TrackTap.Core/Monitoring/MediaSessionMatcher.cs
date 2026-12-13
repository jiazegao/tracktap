namespace TrackTap.Core.Monitoring;

/// <summary>One session in Windows' media controls (SMTC): an app that reports what it plays.</summary>
/// <param name="AppId">The session's source app ID (AUMID), such as "Player.exe" or "Contoso.Player_8wekyb3d8bbwe!App".</param>
/// <param name="Title">What it plays now, if known; only filled in for listing.</param>
public sealed record MediaSessionInfo(string AppId, bool Playing, string Title = "", string Artist = "");

/// <summary>
/// Chooses the media session that names the tracks of the app being recorded (docs/architecture.md, "Track names"). The
/// app's audio process and its media session are separate things in Windows, and nothing links them directly, so
/// Automatic goes by the package and the executable's name.
/// </summary>
public static class MediaSessionMatcher
{
    /// <summary>The setting that matches a session to the recorded app.</summary>
    public const string Auto = "auto";

    /// <summary>The setting that turns track names off.</summary>
    public const string None = "none";

    /// <summary>
    /// The session to read track names from, or null for none.
    /// </summary>
    /// <param name="setting"><see cref="Auto"/>, <see cref="None"/>, or one session's app ID.</param>
    /// <param name="targetFileName">The recorded executable's file name, with or without ".exe".</param>
    /// <param name="packageFamilyName">The recorded process's package family, once it is known.</param>
    public static MediaSessionInfo? Choose(IReadOnlyList<MediaSessionInfo> sessions, string? setting, string targetFileName, string? packageFamilyName)
    {
        setting = string.IsNullOrWhiteSpace(setting) ? Auto : setting.Trim();
        if (setting.Equals(None, StringComparison.OrdinalIgnoreCase)) return null;
        var matches = setting.Equals(Auto, StringComparison.OrdinalIgnoreCase)
            ? sessions.Where(s => Matches(s.AppId, targetFileName, packageFamilyName))
            : sessions.Where(s => s.AppId.Equals(setting, StringComparison.OrdinalIgnoreCase));
        // Several sessions can match (two profiles of one browser, say): the one that is playing names the tracks.
        return matches.OrderByDescending(s => s.Playing).FirstOrDefault();
    }

    /// <summary>
    /// Whether a media session belongs to the recorded app:
    /// <list type="bullet">
    /// <item>its app ID is in the recorded process's package ("Family!App"), which covers packaged apps whose sound
    /// comes from a helper process;</item>
    /// <item>or its app ID, or the last part of it, is the executable's name with or without ".exe": "Player.exe",
    /// "Player", or "{folder}\Vendor\Player.exe".</item>
    /// </list>
    /// </summary>
    public static bool Matches(string appId, string targetFileName, string? packageFamilyName)
    {
        if (string.IsNullOrWhiteSpace(appId)) return false;
        if (!string.IsNullOrEmpty(packageFamilyName) && appId.StartsWith(packageFamilyName + "!", StringComparison.OrdinalIgnoreCase))
            return true;
        string target = Stem(targetFileName);
        if (target.Length == 0) return false;
        int slash = appId.LastIndexOfAny(['\\', '/']);
        return Stem(appId[(slash + 1)..]).Equals(target, StringComparison.OrdinalIgnoreCase);
    }

    private static string Stem(string name)
    {
        name = name.Trim();
        return name.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) ? name[..^4] : name;
    }
}
