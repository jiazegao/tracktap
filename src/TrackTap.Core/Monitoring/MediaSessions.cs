using System.Collections.Concurrent;
using Windows.ApplicationModel;
using Windows.Media.Control;

namespace TrackTap.Core.Monitoring;

/// <summary>Lists the sessions in Windows' media controls, for choosing where track names come from. Read-only.</summary>
public static class MediaSessions
{
    private static readonly ConcurrentDictionary<string, string> Names = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Every media session there is now, with what it plays.</summary>
    public static async Task<List<MediaSessionInfo>> ListAsync()
    {
        var manager = await GlobalSystemMediaTransportControlsSessionManager.RequestAsync();
        var result = new List<MediaSessionInfo>();
        foreach (var session in manager.GetSessions())
        {
            string title = "", artist = "";
            bool playing = false;
            try
            {
                playing = session.GetPlaybackInfo().PlaybackStatus == GlobalSystemMediaTransportControlsSessionPlaybackStatus.Playing;
                var properties = await session.TryGetMediaPropertiesAsync();
                title = properties?.Title ?? "";
                artist = properties?.Artist ?? "";
            }
            catch (Exception)
            {
                // The session went away while it was read; it is listed without a title.
            }
            result.Add(new MediaSessionInfo(session.SourceAppUserModelId, playing, title.Trim(), artist.Trim()));
        }
        return result;
    }

    /// <summary>
    /// A name for a media session's app: the app's own display name when Windows knows the ID, else the readable part
    /// of the ID ("Player" from "Player.exe", "Player" from "Contoso.Player_8wekyb3d8bbwe!App").
    /// </summary>
    public static string DisplayName(string appId) => Names.GetOrAdd(appId, static id =>
    {
        try
        {
            string name = AppInfo.GetFromAppUserModelId(id).DisplayInfo.DisplayName;
            if (!string.IsNullOrWhiteSpace(name)) return name;
        }
        catch (Exception)
        {
            // Not an ID Windows has an app for (most desktop programs); the ID itself is used.
        }
        return ReadablePart(id);
    });

    /// <summary>The readable part of an app ID, when Windows has no name for it.</summary>
    public static string ReadablePart(string appId)
    {
        string id = appId.Trim();
        int bang = id.IndexOf('!');
        if (bang > 0)
        {
            // "Publisher.Name_hash!App" → "Name".
            string family = id[..bang];
            int underscore = family.LastIndexOf('_');
            if (underscore > 0) family = family[..underscore];
            int dot = family.LastIndexOf('.');
            return dot >= 0 && dot < family.Length - 1 ? family[(dot + 1)..] : family;
        }
        int slash = id.LastIndexOfAny(['\\', '/']);
        id = id[(slash + 1)..];
        return id.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) ? id[..^4] : id;
    }
}
