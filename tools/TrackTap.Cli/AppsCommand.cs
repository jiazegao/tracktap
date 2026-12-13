using TrackTap.Core.Locator;
using TrackTap.Core.Monitoring;

namespace TrackTap.Cli;

/// <summary>
/// Lists what the app's two pickers offer: the apps that have audio sessions, and the sessions in Windows' media
/// controls, with the media session Automatic would use for each app. Read-only.
/// </summary>
public static class AppsCommand
{
    public static int Run(Args a)
    {
        var log = new Tee(null);
        using var scanner = new AudioAppScanner();
        var apps = scanner.Scan();
        List<MediaSessionInfo> sessions;
        try
        {
            sessions = MediaSessions.ListAsync().GetAwaiter().GetResult();
        }
        catch (Exception ex)
        {
            log.Line($"Windows' media controls are unavailable: {ex.Message}");
            sessions = [];
        }

        log.Line($"Apps with audio sessions ({apps.Count}); --process takes the file name:");
        foreach (var app in apps)
        {
            var match = MediaSessionMatcher.Choose(sessions, MediaSessionMatcher.Auto, app.FileName, app.PackageFamilyName);
            log.Line($"  {app.FileName,-28} {app.DisplayName,-28} {app.State,-9} meter {Format.Db(app.MeterPeak),6} dBFS   " +
                     $"track names: {(match is null ? "none" : match.AppId)}");
            if (a.Flag("verbose"))
                log.Line($"  {"",-28} {app.ImagePath ?? "(path unknown)"}{(app.PackageFamilyName is null ? "" : $"   package {app.PackageFamilyName}")}");
        }
        if (apps.Count == 0) log.Line("  (none: an app appears once it has played a sound)");

        log.Line();
        log.Line($"Media sessions ({sessions.Count}); --track-names takes the ID:");
        foreach (var s in sessions)
        {
            string what = s.Title.Length == 0 ? "(no title)" : s.Artist.Length == 0 ? s.Title : $"{s.Title} — {s.Artist}";
            log.Line($"  {s.AppId,-50} {MediaSessions.DisplayName(s.AppId),-20} {(s.Playing ? "playing" : "paused"),-8} {what}");
        }
        if (sessions.Count == 0) log.Line("  (none)");
        return 0;
    }
}
