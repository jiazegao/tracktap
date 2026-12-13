using System.Diagnostics;
using System.Globalization;
using System.Text;
using Microsoft.Win32;

namespace TrackTap.Core.Hosting;

/// <summary>Where an install goes. Tests use a temporary folder and a throwaway registry key.</summary>
/// <param name="ProgramDirectory">The program's folder: %LocalAppData%\Programs\TrackTap.</param>
/// <param name="StartMenuShortcut">The Start menu entry: ...\Start Menu\Programs\TrackTap.lnk.</param>
/// <param name="RegistryRoot">The key under HKEY_CURRENT_USER that holds Run and Uninstall.</param>
public sealed record InstallLocations(string ProgramDirectory, string StartMenuShortcut, string RegistryRoot)
{
    public const string ExeName = "TrackTap.exe";

    /// <summary>The list of a build's files, which the publish step writes beside the exe.</summary>
    public const string FileList = "TrackTap.files";

    /// <summary>Per user, so no administrator rights are needed.</summary>
    public static InstallLocations Default { get; } = new(
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Programs", AppPaths.AppName),
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Programs), AppPaths.AppName + ".lnk"),
        @"Software\Microsoft\Windows\CurrentVersion");

    public string ExePath => Path.Combine(ProgramDirectory, ExeName);

    public string RunKey => RegistryRoot + @"\Run";

    public string UninstallKey => RegistryRoot + @"\Uninstall\" + AppPaths.AppName;
}

/// <summary>The copy the uninstall entry describes.</summary>
public sealed record InstalledCopy(string Directory, string? Version)
{
    public Version? ParsedVersion => System.Version.TryParse(Version, out var v) ? v : null;
}

/// <summary>
/// Installs the app for the current user, and Start with Windows (docs/architecture.md, "Install, update, uninstall"):
/// the program folder, a Start menu entry, an entry in Settings › Apps to uninstall it from, and a Run value. No
/// administrator rights or signing are needed.
/// </summary>
public sealed class Installation(InstallLocations locations)
{
    private const string RunValue = AppPaths.AppName;

    public InstallLocations Locations => locations;

    /// <summary>What the uninstall entry says is installed, or null if nothing is.</summary>
    public InstalledCopy? Installed()
    {
        using var key = Registry.CurrentUser.OpenSubKey(locations.UninstallKey);
        return key?.GetValue("InstallLocation") is string dir ? new InstalledCopy(dir, key.GetValue("DisplayVersion") as string) : null;
    }

    /// <summary>Whether this exe is the one in the program folder.</summary>
    public bool IsInstalledExe(string exePath) => SameFolder(Path.GetDirectoryName(Path.GetFullPath(exePath))!, locations.ProgramDirectory);

    /// <summary>
    /// The files of a build in a folder: those its TrackTap.files lists, and the list itself. Without a list (a
    /// build copied by hand), the exe, the README and the native libraries. Only plain file names count, so a list
    /// can't reach outside the folder.
    /// </summary>
    public static List<string> BuildFiles(string directory)
    {
        string list = Path.Combine(directory, InstallLocations.FileList);
        IEnumerable<string> names = File.Exists(list)
            ? File.ReadAllLines(list).Select(l => l.Trim()).Where(l => l.Length > 0)
            : [InstallLocations.ExeName, "README.md", "LICENSE.txt", "THIRD-PARTY-NOTICES.md", "libmp3lame.64.dll", .. Directory.Exists(directory)
                ? Directory.EnumerateFiles(directory, "*_cor3.dll").Select(f => Path.GetFileName(f))
                : []];
        var files = new List<string>();
        foreach (string name in names.Distinct(StringComparer.OrdinalIgnoreCase))
        {
            if (name != Path.GetFileName(name) || name.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 || name is "." or "..") continue;
            string path = Path.Combine(directory, name);
            if (File.Exists(path)) files.Add(path);
        }
        if (File.Exists(list)) files.Add(list);
        return files;
    }

    /// <summary>
    /// Installs or updates: copies the build's files from <paramref name="sourceDirectory"/> into the program folder
    /// (removing files an older build had that this one doesn't), and writes the Start menu and uninstall entries. If
    /// Start with Windows is on, it moves to the installed copy. The installed copy must not be running.
    /// </summary>
    public void Install(string sourceDirectory, string version)
    {
        var files = BuildFiles(sourceDirectory);
        if (!files.Any(f => Path.GetFileName(f).Equals(InstallLocations.ExeName, StringComparison.OrdinalIgnoreCase)))
            throw new FileNotFoundException($"{InstallLocations.ExeName} isn't in {sourceDirectory}.");

        if (!SameFolder(sourceDirectory, locations.ProgramDirectory))
        {
            Directory.CreateDirectory(locations.ProgramDirectory);
            var names = files.Select(Path.GetFileName).ToHashSet(StringComparer.OrdinalIgnoreCase);
            foreach (string old in BuildFiles(locations.ProgramDirectory))
                if (!names.Contains(Path.GetFileName(old))) TryDelete(old);
            foreach (string file in files) CopyWithRetry(file, Path.Combine(locations.ProgramDirectory, Path.GetFileName(file)));
        }

        string exe = locations.ExePath;
        ShellLink.Create(locations.StartMenuShortcut, exe, "", locations.ProgramDirectory, "Records an app's sound and saves each track as a tagged MP3", exe);
        ShellLink.NotifyChanged(exe);
        ShellLink.NotifyChanged(locations.StartMenuShortcut);
        long bytes = BuildFiles(locations.ProgramDirectory).Sum(f => new FileInfo(f).Length);
        using (var key = Registry.CurrentUser.CreateSubKey(locations.UninstallKey))
        {
            key.SetValue("DisplayName", AppPaths.AppName);
            key.SetValue("DisplayVersion", version);
            key.SetValue("InstallLocation", locations.ProgramDirectory);
            key.SetValue("DisplayIcon", exe + ",0");
            key.SetValue("UninstallString", $"\"{exe}\" --uninstall");
            key.SetValue("QuietUninstallString", $"\"{exe}\" --uninstall --quiet");
            key.SetValue("NoModify", 1, RegistryValueKind.DWord);
            key.SetValue("NoRepair", 1, RegistryValueKind.DWord);
            key.SetValue("EstimatedSize", (int)Math.Min(int.MaxValue, bytes / 1024), RegistryValueKind.DWord);
            key.SetValue("InstallDate", DateTime.Now.ToString("yyyyMMdd", CultureInfo.InvariantCulture));
        }
        if (StartWithWindowsCommand is not null) SetStartWithWindows(true, exe);
    }

    /// <summary>
    /// Removes the Start menu entry, the uninstall entry, Start with Windows (unless it starts another copy that
    /// exists) and the build's files, then the program folder if nothing else is in it. Songs, recordings and settings
    /// are kept.
    /// </summary>
    /// <returns>
    /// True if <paramref name="runningExe"/> is the installed one: a running exe can't be deleted, so its files are
    /// left for <see cref="DeleteAfterExit"/>.
    /// </returns>
    public bool Uninstall(string runningExe)
    {
        if (TargetOf(StartWithWindowsCommand) is { } target && (IsInstalledExe(target) || !File.Exists(target)))
            SetStartWithWindows(false, runningExe);
        TryDelete(locations.StartMenuShortcut);
        Registry.CurrentUser.DeleteSubKeyTree(locations.UninstallKey, throwOnMissingSubKey: false);

        if (IsInstalledExe(runningExe)) return true;
        foreach (string file in BuildFiles(locations.ProgramDirectory)) TryDelete(file);
        try
        {
            if (Directory.Exists(locations.ProgramDirectory) && !Directory.EnumerateFileSystemEntries(locations.ProgramDirectory).Any())
                Directory.Delete(locations.ProgramDirectory);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Left behind; harmless.
        }
        return false;
    }

    /// <summary>
    /// Deletes the build's files from the program folder, and the folder if that leaves it empty, once process
    /// <paramref name="processId"/> (the uninstaller, running from that folder) has exited: a hidden PowerShell waits
    /// for it, for up to ten minutes. Only the files the build lists are deleted, never the folder's other contents.
    /// </summary>
    /// <returns>The PowerShell process, for tests to wait on.</returns>
    public Process? DeleteAfterExit(int processId)
    {
        static string Quote(string path) => "'" + path.Replace("'", "''", StringComparison.Ordinal) + "'";
        var files = BuildFiles(locations.ProgramDirectory);
        string dir = Quote(locations.ProgramDirectory);
        var script = new StringBuilder();
        script.Append($"Wait-Process -Id {processId} -Timeout 600 -ErrorAction SilentlyContinue; Start-Sleep -Milliseconds 300; ");
        if (files.Count > 0) script.Append($"Remove-Item -LiteralPath {string.Join(",", files.Select(Quote))} -Force -ErrorAction SilentlyContinue; ");
        script.Append($"if ((Test-Path -LiteralPath {dir}) -and -not (Get-ChildItem -LiteralPath {dir} -Force)) {{ Remove-Item -LiteralPath {dir} -Force -ErrorAction SilentlyContinue }}");
        // -EncodedCommand takes the script as Base64 UTF-16, so no quoting rules of the command line apply.
        string encoded = Convert.ToBase64String(Encoding.Unicode.GetBytes(script.ToString()));
        return Process.Start(new ProcessStartInfo("powershell.exe", $"-NoProfile -NonInteractive -WindowStyle Hidden -EncodedCommand {encoded}")
        {
            CreateNoWindow = true,
            UseShellExecute = false,
            WindowStyle = ProcessWindowStyle.Hidden,
            WorkingDirectory = Path.GetTempPath(),
        });
    }

    /// <summary>The Run value: the command Windows runs at sign-in, or null if Start with Windows is off.</summary>
    public string? StartWithWindowsCommand
    {
        get
        {
            using var key = Registry.CurrentUser.OpenSubKey(locations.RunKey);
            return key?.GetValue(RunValue) as string;
        }
    }

    /// <summary>Turns Start with Windows on for <paramref name="exePath"/>, in the tray, or off.</summary>
    public void SetStartWithWindows(bool on, string exePath)
    {
        using var key = Registry.CurrentUser.CreateSubKey(locations.RunKey);
        if (on) key.SetValue(RunValue, StartCommand(exePath));
        else key.DeleteValue(RunValue, throwOnMissingValue: false);
    }

    /// <summary>Points Start with Windows at <paramref name="exePath"/> if it starts an exe that no longer exists.</summary>
    /// <returns>True if it was repaired.</returns>
    public bool RepairStartWithWindows(string exePath)
    {
        if (TargetOf(StartWithWindowsCommand) is not { } target || File.Exists(target)) return false;
        SetStartWithWindows(true, exePath);
        return true;
    }

    public static string StartCommand(string exePath) => $"\"{exePath}\" --minimized";

    /// <summary>The exe a command line starts: "C:\x\a.exe" --minimized → C:\x\a.exe.</summary>
    public static string? TargetOf(string? command)
    {
        if (string.IsNullOrWhiteSpace(command)) return null;
        command = command.Trim();
        if (command[0] == '"')
        {
            int end = command.IndexOf('"', 1);
            return end > 1 ? command[1..end] : null;
        }
        int space = command.IndexOf(' ');
        return space < 0 ? command : command[..space];
    }

    /// <summary>Copies a file, retrying for up to 10 s while the old copy is still locked by a process that is exiting.</summary>
    private static void CopyWithRetry(string source, string destination)
    {
        for (int attempt = 1; ; attempt++)
        {
            try
            {
                File.Copy(source, destination, overwrite: true);
                return;
            }
            catch (IOException) when (attempt < 20)
            {
                Thread.Sleep(500);
            }
        }
    }

    private static void TryDelete(string file)
    {
        try
        {
            if (File.Exists(file)) File.Delete(file);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Left behind; harmless.
        }
    }

    private static bool SameFolder(string a, string b) =>
        string.Equals(Path.GetFullPath(a).TrimEnd('\\'), Path.GetFullPath(b).TrimEnd('\\'), StringComparison.OrdinalIgnoreCase);
}
