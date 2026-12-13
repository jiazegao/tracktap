using TrackTap.Core.Locator;
using TrackTap.Core.Monitoring;

namespace TrackTap.Tests;

public class AudioAppsTests
{
    private const int Own = 999;

    private static AudioSessionInfo Session(int pid, SessionActivity state = SessionActivity.Active, float peak = 0, string? name = null) =>
        new(pid, "Speakers", state, 1f, false, peak, null, name);

    private static readonly Dictionary<int, ExecutableFacts> Processes = new()
    {
        [10] = new("HarborPlayer.exe", @"C:\Program Files\Harbor\HarborPlayer.exe", "Harbor Player", null, null),
        [11] = new("HarborPlayer.exe", @"C:\Program Files\Harbor\HarborPlayer.exe", "Harbor Player", null, null),
        [20] = new("browser.exe", @"C:\Program Files\Browser\browser.exe", "", null, null),
        [30] = new("ContosoAgent.exe", @"C:\Program Files\WindowsApps\Contoso.Player_1.0\ContosoAgent.exe", "ContosoAgent", "Contoso.Player_8wekyb3d8bbwe", "Contoso Player"),
        [Own] = new("TrackTap.exe", null, "TrackTap", null, null),
    };

    private static List<AudioApp> Group(params AudioSessionInfo[] sessions) =>
        AudioAppScanner.Group(sessions, pid => Processes.GetValueOrDefault(pid), Own);

    [Fact]
    public void SessionsAreGroupedByExecutable()
    {
        var apps = Group(Session(10, SessionActivity.Inactive, 0.1f), Session(11, SessionActivity.Active, 0.4f), Session(20, SessionActivity.Inactive));

        Assert.Equal(["browser.exe", "HarborPlayer.exe"], apps.Select(a => a.FileName));
        var player = apps[1];
        Assert.Equal("Harbor Player", player.DisplayName);
        Assert.Equal(SessionActivity.Active, player.State);
        Assert.Equal(0.4f, player.MeterPeak);
        Assert.Equal(@"C:\Program Files\Harbor\HarborPlayer.exe", player.ImagePath);
        Assert.Equal("HarborPlayer", player.Stem);
    }

    [Fact]
    public void ThisProcessTheSystemSoundsAndVanishedProcessesAreLeftOut()
    {
        var apps = Group(Session(Own), Session(0, name: @"@%SystemRoot%\System32\AudioSrv.Dll,-202"), Session(4242), Session(20));

        Assert.Equal("browser.exe", Assert.Single(apps).FileName);
    }

    [Fact]
    public void TheNameIsTheSessionsThenThePackagesThenTheFilesDescriptionThenTheFileName()
    {
        Assert.Equal("Harbor Radio", Group(Session(10, name: "Harbor Radio")).Single().DisplayName);
        Assert.Equal("Contoso Player", Group(Session(30)).Single().DisplayName);
        Assert.Equal("Harbor Player", Group(Session(10)).Single().DisplayName);
        Assert.Equal("browser", Group(Session(20)).Single().DisplayName);
        // Windows' own sessions name themselves with a resource reference, which isn't a name.
        Assert.Equal("Harbor Player", Group(Session(10, name: "@%SystemRoot%\\System32\\x.dll,-1")).Single().DisplayName);
    }

    [Fact]
    public void TheMostActiveSessionsNameWins()
    {
        var apps = Group(Session(10, SessionActivity.Inactive, name: "Idle Window"), Session(11, SessionActivity.Active, name: "Now Playing"));
        Assert.Equal("Now Playing", apps.Single().DisplayName);
    }

    [Fact]
    public void APackagedAppKeepsItsPackageFamily()
    {
        Assert.Equal("Contoso.Player_8wekyb3d8bbwe", Group(Session(30)).Single().PackageFamilyName);
        Assert.Null(Group(Session(10)).Single().PackageFamilyName);
    }
}

public class MediaSessionMatcherTests
{
    private static MediaSessionInfo S(string id, bool playing = false) => new(id, playing);

    [Theory]
    [InlineData("HarborPlayer.exe", "HarborPlayer.exe", null, true)]
    [InlineData("harborplayer.EXE", "HarborPlayer", null, true)]
    [InlineData("HarborPlayer", "HarborPlayer.exe", null, true)]                                  // an ID without ".exe"
    [InlineData(@"{6D809377-6AF0-444B-8957-A3773F02200E}\Harbor\HarborPlayer.exe", "HarborPlayer.exe", null, true)]
    [InlineData("HarborPlayerHelper.exe", "HarborPlayer.exe", null, false)]
    [InlineData("OtherPlayer.exe", "HarborPlayer.exe", null, false)]
    [InlineData("308046B0AF4A39CB", "browser.exe", null, false)]                                  // an ID that says nothing
    [InlineData("Contoso.Player_8wekyb3d8bbwe!App", "ContosoAgent.exe", "Contoso.Player_8wekyb3d8bbwe", true)]   // a helper process of the package
    [InlineData("Contoso.Player_8wekyb3d8bbwe!App", "ContosoAgent.exe", null, false)]             // the package isn't known yet
    [InlineData("Contoso.PlayerPro_8wekyb3d8bbwe!App", "ContosoAgent.exe", "Contoso.Player_8wekyb3d8bbwe", false)]
    [InlineData("", "HarborPlayer.exe", null, false)]
    public void ASessionIsTheAppsByItsPackageOrItsExecutablesName(string appId, string target, string? family, bool expected) =>
        Assert.Equal(expected, MediaSessionMatcher.Matches(appId, target, family));

    [Fact]
    public void AutomaticPicksTheAppsOwnSession()
    {
        MediaSessionInfo[] sessions = [S("browser.exe", playing: true), S("HarborPlayer.exe")];
        Assert.Equal("HarborPlayer.exe", MediaSessionMatcher.Choose(sessions, "auto", "HarborPlayer.exe", null)!.AppId);
        Assert.Equal("HarborPlayer.exe", MediaSessionMatcher.Choose(sessions, null, "HarborPlayer.exe", null)!.AppId);
        Assert.Null(MediaSessionMatcher.Choose(sessions, "auto", "game.exe", null));
    }

    [Fact]
    public void OfSeveralMatchesThePlayingOneWins()
    {
        MediaSessionInfo[] sessions = [S("browser.exe"), S(@"profile2\browser.exe", playing: true)];
        Assert.Equal(@"profile2\browser.exe", MediaSessionMatcher.Choose(sessions, "auto", "browser.exe", null)!.AppId);
    }

    [Fact]
    public void AFixedSessionIsUsedWhateverTheAppIs()
    {
        MediaSessionInfo[] sessions = [S("browser.exe"), S("HarborPlayer.exe")];
        Assert.Equal("browser.exe", MediaSessionMatcher.Choose(sessions, "BROWSER.exe", "HarborPlayer.exe", null)!.AppId);
        Assert.Null(MediaSessionMatcher.Choose(sessions, "gone.exe", "HarborPlayer.exe", null));
    }

    [Fact]
    public void NoneTurnsTrackNamesOff()
    {
        Assert.Null(MediaSessionMatcher.Choose([S("HarborPlayer.exe", playing: true)], "none", "HarborPlayer.exe", null));
    }

    [Theory]
    [InlineData("HarborPlayer.exe", "HarborPlayer")]
    [InlineData("Contoso.Player_8wekyb3d8bbwe!App", "Player")]
    [InlineData(@"{6D809377}\Harbor\HarborPlayer.exe", "HarborPlayer")]
    [InlineData("308046B0AF4A39CB", "308046B0AF4A39CB")]
    public void AnAppIdHasAReadablePart(string appId, string expected) => Assert.Equal(expected, MediaSessions.ReadablePart(appId));
}
