using System.Diagnostics;
using TrackTap.Core.Hosting;
using Microsoft.Win32;

namespace TrackTap.Tests;

/// <summary>
/// The installer against a temporary folder and a throwaway key under HKCU\Software\TrackTap-Tests, deleted
/// afterwards; never the real Start menu, Run key or uninstall list.
/// </summary>
public class InstallationTests : IDisposable
{
    private const string TestRoot = @"Software\TrackTap-Tests";
    private readonly TempDir _dir = new();
    private readonly string _registryRoot = $@"{TestRoot}\{Guid.NewGuid():N}";
    private readonly Installation _installation;

    public InstallationTests()
    {
        _installation = new Installation(new InstallLocations(_dir.File("Programs\\TrackTap"), _dir.File("Start Menu\\TrackTap.lnk"), _registryRoot));
    }

    public void Dispose()
    {
        Registry.CurrentUser.DeleteSubKeyTree(_registryRoot, throwOnMissingSubKey: false);
        using (var root = Registry.CurrentUser.OpenSubKey(TestRoot, writable: false))
        {
            if (root is { SubKeyCount: 0, ValueCount: 0 }) Registry.CurrentUser.DeleteSubKey(TestRoot, throwOnMissingSubKey: false);
        }
        _dir.Dispose();
    }

    /// <summary>A published build's folder: the exe, the README, native libraries and the list, plus a stray file.</summary>
    private string Build(string name, params string[] natives)
    {
        string dir = _dir.File(name);
        Directory.CreateDirectory(dir);
        string[] files = [InstallLocations.ExeName, "README.md", "libmp3lame.64.dll", .. natives];
        foreach (string file in files) File.WriteAllText(Path.Combine(dir, file), $"{name} {file}");
        File.WriteAllLines(Path.Combine(dir, InstallLocations.FileList), files);
        File.WriteAllText(Path.Combine(dir, "holiday photo.jpg"), "not part of the build");
        return dir;
    }

    private string Program(string file) => Path.Combine(_installation.Locations.ProgramDirectory, file);

    private RegistryKey? UninstallKey() => Registry.CurrentUser.OpenSubKey(_installation.Locations.UninstallKey);

    [Fact]
    public void InstallsTheBuildsFilesAShortcutAndAnUninstallEntry()
    {
        Assert.Null(_installation.Installed());
        _installation.Install(Build("download", "wpfgfx_cor3.dll"), "0.5.0");

        foreach (string file in new[] { InstallLocations.ExeName, "README.md", "libmp3lame.64.dll", "wpfgfx_cor3.dll", InstallLocations.FileList })
            Assert.True(File.Exists(Program(file)), file);
        Assert.False(File.Exists(Program("holiday photo.jpg")));

        var link = ShellLink.Read(_installation.Locations.StartMenuShortcut);
        Assert.NotNull(link);
        Assert.Equal(_installation.Locations.ExePath, link.Value.Target, ignoreCase: true);

        var installed = _installation.Installed()!;
        Assert.Equal(_installation.Locations.ProgramDirectory, installed.Directory);
        Assert.Equal(new Version(0, 5, 0), installed.ParsedVersion);
        using var key = UninstallKey()!;
        Assert.Equal("TrackTap", key.GetValue("DisplayName"));
        Assert.Equal($"\"{_installation.Locations.ExePath}\" --uninstall", key.GetValue("UninstallString"));
        Assert.Equal(1, key.GetValue("NoModify"));
        Assert.True(_installation.IsInstalledExe(_installation.Locations.ExePath));
        Assert.False(_installation.IsInstalledExe(_dir.File(@"download\TrackTap.exe")));
    }

    [Fact]
    public void AnUpdateReplacesTheFilesAndMovesStartWithWindows()
    {
        _installation.Install(Build("v1", "wpfgfx_cor3.dll", "old_cor3.dll"), "0.5.0");
        string portable = _dir.File(@"v2\TrackTap.exe");
        _installation.SetStartWithWindows(true, portable);

        _installation.Install(Build("v2", "wpfgfx_cor3.dll"), "0.5.1");

        Assert.Equal("v2 TrackTap.exe", File.ReadAllText(Program(InstallLocations.ExeName)));
        Assert.False(File.Exists(Program("old_cor3.dll"))); // the new build doesn't have it
        Assert.Equal(new Version(0, 5, 1), _installation.Installed()!.ParsedVersion);
        Assert.Equal(Installation.StartCommand(_installation.Locations.ExePath), _installation.StartWithWindowsCommand);
    }

    [Fact]
    public void StartWithWindowsIsARunValueThatCanBeRepaired()
    {
        string exe = _dir.File(@"somewhere\TrackTap.exe");
        Assert.Null(_installation.StartWithWindowsCommand);
        _installation.SetStartWithWindows(true, exe);
        Assert.Equal($"\"{exe}\" --minimized", _installation.StartWithWindowsCommand);
        Assert.Equal(exe, Installation.TargetOf(_installation.StartWithWindowsCommand));

        // It points to an exe that no longer exists: the copy that is running takes it over.
        string current = Path.Combine(Build("current"), InstallLocations.ExeName);
        Assert.True(_installation.RepairStartWithWindows(current));
        Assert.Equal(current, Installation.TargetOf(_installation.StartWithWindowsCommand));
        Assert.False(_installation.RepairStartWithWindows(exe)); // it points to one that exists now

        _installation.SetStartWithWindows(false, current);
        Assert.Null(_installation.StartWithWindowsCommand);
        Assert.False(_installation.RepairStartWithWindows(current));
    }

    [Theory]
    [InlineData("\"C:\\Program Files\\A B\\a.exe\" --minimized", "C:\\Program Files\\A B\\a.exe")]
    [InlineData("C:\\x\\a.exe --minimized", "C:\\x\\a.exe")]
    [InlineData("C:\\x\\a.exe", "C:\\x\\a.exe")]
    [InlineData("  ", null)]
    [InlineData("\"", null)]
    public void TheTargetOfACommandLine(string command, string? target) => Assert.Equal(target, Installation.TargetOf(command));

    [Fact]
    public void UninstallRemovesEverythingItAdded()
    {
        _installation.Install(Build("download", "wpfgfx_cor3.dll"), "0.5.0");
        _installation.SetStartWithWindows(true, _installation.Locations.ExePath);

        _installation.Uninstall(_dir.File(@"download\TrackTap.exe"));

        Assert.False(Directory.Exists(_installation.Locations.ProgramDirectory));
        Assert.False(File.Exists(_installation.Locations.StartMenuShortcut));
        Assert.Null(UninstallKey());
        Assert.Null(_installation.Installed());
        Assert.Null(_installation.StartWithWindowsCommand);
    }

    [Fact]
    public void UninstallLeavesAnotherCopysStartWithWindowsAndForeignFiles()
    {
        _installation.Install(Build("download"), "0.5.0");
        string other = Path.Combine(Build("portable"), InstallLocations.ExeName);
        _installation.SetStartWithWindows(true, other);
        File.WriteAllText(Program("notes.txt"), "the user's");

        _installation.Uninstall(other);

        Assert.Equal(other, Installation.TargetOf(_installation.StartWithWindowsCommand));
        Assert.True(File.Exists(Program("notes.txt")));
        Assert.False(File.Exists(Program(InstallLocations.ExeName)));
    }

    [Fact]
    public void TheFilesOfARunningUninstallerGoOnceItHasExited()
    {
        _installation.Install(Build("download", "wpfgfx_cor3.dll"), "0.5.0");
        File.WriteAllText(Program("notes.txt"), "the user's");
        // A stand-in for the uninstaller that runs from the program folder: it lives for about two seconds.
        using var uninstaller = Process.Start(new ProcessStartInfo("cmd.exe", "/d /c ping -n 3 127.0.0.1 >nul") { CreateNoWindow = true, UseShellExecute = false })!;
        Assert.True(_installation.Uninstall(Path.Combine(_installation.Locations.ProgramDirectory, InstallLocations.ExeName)));
        Assert.True(File.Exists(Program(InstallLocations.ExeName))); // not yet

        using var cleanup = _installation.DeleteAfterExit(uninstaller.Id)!;
        Assert.True(cleanup.WaitForExit(60_000));
        Assert.True(uninstaller.HasExited);
        Assert.True(cleanup.ExitTime >= uninstaller.ExitTime);
        Assert.Equal(["notes.txt"], Directory.GetFiles(_installation.Locations.ProgramDirectory).Select(Path.GetFileName));
        Assert.Null(_installation.Installed());

        // Once the folder holds nothing else, it goes too.
        File.Delete(Program("notes.txt"));
        using var again = _installation.DeleteAfterExit(int.MaxValue)!; // no process has it: Windows' ids are multiples of 4
        Assert.True(again.WaitForExit(60_000));
        Assert.False(Directory.Exists(_installation.Locations.ProgramDirectory));
    }

    [Fact]
    public void AListCannotReachOutsideItsFolder()
    {
        string dir = Build("evil");
        File.WriteAllLines(Path.Combine(dir, InstallLocations.FileList), [InstallLocations.ExeName, @"..\secret.txt", @"C:\Windows\win.ini", "..", "missing.dll"]);
        File.WriteAllText(_dir.File("secret.txt"), "x");

        var files = Installation.BuildFiles(dir).Select(Path.GetFileName).ToList();
        Assert.Equal([InstallLocations.ExeName, InstallLocations.FileList], files);
    }

    [Fact]
    public void WithoutAListTheExeReadmeAndNativeLibrariesAreTheBuild()
    {
        string dir = Build("by-hand", "PresentationNative_cor3.dll");
        File.Delete(Path.Combine(dir, InstallLocations.FileList));
        var files = Installation.BuildFiles(dir).Select(Path.GetFileName).Order(StringComparer.OrdinalIgnoreCase).ToList();
        Assert.Equal(["libmp3lame.64.dll", "PresentationNative_cor3.dll", "README.md", "TrackTap.exe"], files);
    }
}

public class SelfCheckTests
{
    [Fact]
    public void TheChecksThatNeedNoDevicePass()
    {
        using var dir = new TempDir();
        var paths = AppPaths.Under(dir.Path);
        var settings = RecorderSettings.Defaults(paths);

        var results = SelfCheck.Run(paths, settings);

        foreach (string name in new[] { "LAME", "Covers", "Tags", "Settings folder", "Data folder", "Library folder", "Recordings folder" })
        {
            var result = Assert.Single(results, r => r.Name == name);
            Assert.True(result.Passed, $"{name}: {result.Detail}");
        }
        Assert.Contains("LAME3.100", Assert.Single(results, r => r.Name == "LAME").Detail);
        Assert.Empty(Directory.GetFiles(dir.Path, "~ttap-check-*", SearchOption.AllDirectories));

        string report = SelfCheck.Report(results, "heading");
        Assert.StartsWith("heading", report);
        Assert.Contains("pass  LAME", report);
    }
}
