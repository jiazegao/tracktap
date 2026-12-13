using System.Diagnostics;
using Windows.Management.Deployment;

namespace TrackTap.Core.Locator;

/// <summary>
/// An app that has audio sessions: every process of one executable. The executable's file name is how the app is
/// remembered and found again, because process IDs change each time it starts.
/// </summary>
/// <param name="FileName">The executable's file name, such as "Player.exe".</param>
/// <param name="DisplayName">A name for people: the session's own name, the package's, the file's description, or the file name.</param>
/// <param name="State">The most active of its sessions.</param>
/// <param name="MeterPeak">The loudest of its sessions' meters, linear.</param>
/// <param name="ImagePath">The executable's full path, if it could be read (for its icon).</param>
/// <param name="PackageFamilyName">The package family of a packaged (Store) app; null for an ordinary program.</param>
public sealed record AudioApp(string FileName, string DisplayName, SessionActivity State, float MeterPeak, string? ImagePath, string? PackageFamilyName)
{
    /// <summary>The file name without ".exe".</summary>
    public string Stem => SystemTargetScanner.NormalizeName(FileName);
}

/// <summary>What is known about a process's executable.</summary>
/// <param name="Description">The executable's file description ("Contoso Player"), if it has one.</param>
/// <param name="PackageName">The display name of the package it belongs to, if any.</param>
public sealed record ExecutableFacts(string FileName, string? ImagePath, string? Description, string? PackageFamilyName, string? PackageName);

/// <summary>Lists the apps that have audio sessions (docs/architecture.md, "Choosing the app").</summary>
/// <remarks>Call from MTA threads only (the thread pool is MTA), never a UI thread.</remarks>
public sealed class AudioAppScanner : IDisposable
{
    private readonly AudioSessionScanner _sessions = new();
    private readonly Dictionary<string, ExecutableFacts> _byPath = new(StringComparer.OrdinalIgnoreCase);
    private readonly int _ownProcessId = Environment.ProcessId;

    /// <summary>The apps with audio sessions now, by name. This process and the system sounds are left out.</summary>
    public List<AudioApp> Scan() => Group(_sessions.Scan(), FactsOf, _ownProcessId);

    /// <summary>Groups sessions by executable. Pure, so it can be tested without a sound card.</summary>
    /// <param name="factsOf">What is known about a process, or null if it has gone.</param>
    public static List<AudioApp> Group(IReadOnlyList<AudioSessionInfo> sessions, Func<int, ExecutableFacts?> factsOf, int ownProcessId)
    {
        var apps = new Dictionary<string, (ExecutableFacts Facts, SessionActivity State, float Peak, string? SessionName)>(StringComparer.OrdinalIgnoreCase);
        var facts = new Dictionary<int, ExecutableFacts?>();
        foreach (var session in sessions)
        {
            // PID 0 owns the system sounds session.
            if (session.ProcessId == 0 || session.ProcessId == ownProcessId) continue;
            if (!facts.TryGetValue(session.ProcessId, out var f)) facts[session.ProcessId] = f = factsOf(session.ProcessId);
            if (f is null || f.FileName.Length == 0) continue;

            string? name = PlainName(session.DisplayName);
            if (apps.TryGetValue(f.FileName, out var app))
            {
                // The name of the most active session wins; a later process may know more about the executable.
                bool better = session.State > app.State;
                apps[f.FileName] = (
                    app.Facts.ImagePath is null && f.ImagePath is not null ? f : app.Facts,
                    better ? session.State : app.State,
                    Math.Max(app.Peak, session.MeterPeak),
                    better && name is not null ? name : app.SessionName ?? name);
            }
            else
            {
                apps[f.FileName] = (f, session.State, session.MeterPeak, name);
            }
        }

        return apps.Values
            .Select(a => new AudioApp(a.Facts.FileName, NameFor(a.Facts, a.SessionName), a.State, a.Peak, a.Facts.ImagePath, a.Facts.PackageFamilyName))
            .OrderBy(a => a.DisplayName, StringComparer.CurrentCultureIgnoreCase)
            .ThenBy(a => a.FileName, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    /// <summary>The name to show: the session's own, then the package's, then the file's description, then the file name.</summary>
    public static string NameFor(ExecutableFacts facts, string? sessionName = null)
    {
        foreach (string? candidate in new[] { PlainName(sessionName), PlainName(facts.PackageName), PlainName(facts.Description) })
            if (candidate is not null) return candidate;
        return SystemTargetScanner.NormalizeName(facts.FileName);
    }

    /// <summary>A name people can read, or null: Windows' own sessions give a resource reference ("@%SystemRoot%\...,-202").</summary>
    private static string? PlainName(string? name)
    {
        name = name?.Trim();
        return string.IsNullOrEmpty(name) || name.StartsWith('@') ? null : name;
    }

    /// <summary>Reads a process's executable facts; they are kept by path, since a file's description doesn't change.</summary>
    public ExecutableFacts? FactsOf(int processId)
    {
        string? path = ProcessFacts.ImagePath(processId);
        if (path is null)
        {
            // Protected, or gone. The name alone still lets it be chosen and captured.
            try
            {
                using var process = Process.GetProcessById(processId);
                return new ExecutableFacts(process.ProcessName + ".exe", null, null, null, null);
            }
            catch (Exception ex) when (ex is ArgumentException or InvalidOperationException)
            {
                return null;
            }
        }
        if (_byPath.TryGetValue(path, out var known)) return known;

        string? description = null;
        try
        {
            description = FileVersionInfo.GetVersionInfo(path).FileDescription;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            // No version information to read.
        }
        string? family = ProcessFacts.PackageFamilyName(processId);
        var facts = new ExecutableFacts(Path.GetFileName(path), path, description, family, family is null ? null : PackageName(family));
        _byPath[path] = facts;
        return facts;
    }

    /// <summary>The display name of the user's installed package of a family, if Windows gives one.</summary>
    private static string? PackageName(string packageFamilyName)
    {
        try
        {
            foreach (var package in new PackageManager().FindPackagesForUser(string.Empty, packageFamilyName))
            {
                string name = package.DisplayName;
                if (!string.IsNullOrWhiteSpace(name)) return name;
            }
        }
        catch (Exception)
        {
            // Not allowed, or the package has no name to give; the file's description is used instead.
        }
        return null;
    }

    public void Dispose() => _sessions.Dispose();
}
