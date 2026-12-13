using System.Text;

namespace TrackTap.Core.Library;

/// <summary>Windows-safe file and folder names (docs/architecture.md, "File naming").</summary>
public static class FileNames
{
    /// <summary>The longest folder or file name made, without its extension.</summary>
    public const int MaxComponent = 120;

    /// <summary>Windows' MAX_PATH is 260 characters, including the terminating null.</summary>
    public const int MaxPath = 259;

    /// <summary>Names are never shortened below this.</summary>
    public const int MinComponent = 16;

    /// <summary>Room kept after a file name for a collision suffix.</summary>
    public const string SuffixRoom = " (99)";

    /// <summary>The length of the temporary name a song is written under before it is renamed.</summary>
    public const int TempNameLength = 16;

    private const string Forbidden = "<>:\"/\\|?*";

    private static readonly HashSet<string> Reserved = new(StringComparer.OrdinalIgnoreCase)
    {
        "CON", "PRN", "AUX", "NUL",
        "COM0", "COM1", "COM2", "COM3", "COM4", "COM5", "COM6", "COM7", "COM8", "COM9", "COM¹", "COM²", "COM³",
        "LPT0", "LPT1", "LPT2", "LPT3", "LPT4", "LPT5", "LPT6", "LPT7", "LPT8", "LPT9", "LPT¹", "LPT²", "LPT³",
    };

    /// <summary>A tag value safe to put inside a name: Windows' forbidden characters, path separators included, become "_".</summary>
    public static string CleanField(string? value)
    {
        if (string.IsNullOrEmpty(value)) return "";
        var builder = new StringBuilder(value.Length);
        foreach (char c in value) builder.Append(c < 0x20 || c == 0x7F || Forbidden.Contains(c) ? '_' : c);
        return builder.ToString().Trim();
    }

    /// <summary>
    /// A whole folder or file name (without extension): cleaned, no more than <paramref name="maxLength"/>
    /// characters, without the leading spaces or trailing dots and spaces Windows strips, and not a reserved device name.
    /// </summary>
    public static string CleanComponent(string? name, int maxLength = MaxComponent)
    {
        string s = Truncate(CleanField(name), maxLength).Trim().TrimEnd('.', ' ');
        if (s.Length == 0) return "_";
        int dot = s.IndexOf('.');
        string stem = (dot < 0 ? s : s[..dot]).TrimEnd(' ');
        if (Reserved.Contains(stem)) s = stem + "_" + (dot < 0 ? "" : s[dot..]);
        return s;
    }

    /// <summary>The first <paramref name="maxLength"/> characters, without splitting a surrogate pair.</summary>
    public static string Truncate(string s, int maxLength)
    {
        if (s.Length <= maxLength) return s;
        int cut = Math.Max(0, maxLength);
        if (cut > 0 && char.IsHighSurrogate(s[cut - 1])) cut--;
        return s[..cut];
    }

    /// <summary>
    /// Shortens the longest names, all to the same length, until root\a\b\name + " (99)" + extension fits in
    /// <see cref="MaxPath"/> (as does the temporary name). Throws <see cref="PathTooLongException"/> if that would
    /// take a name below <see cref="MinComponent"/> characters.
    /// </summary>
    public static IReadOnlyList<string> Fit(string root, IReadOnlyList<string> components, string extension)
    {
        if (components.Count == 0) throw new ArgumentException("A path needs a file name.", nameof(components));
        int rootLength = Path.GetFullPath(root).TrimEnd('\\').Length;
        int Total(IReadOnlyList<string> parts)
        {
            int folders = parts.Take(parts.Count - 1).Sum(p => p.Length + 1);
            int file = Math.Max(parts[^1].Length + SuffixRoom.Length + extension.Length, TempNameLength);
            return rootLength + 1 + folders + file;
        }
        if (Total(components) <= MaxPath) return components;
        for (int cap = components.Max(p => p.Length) - 1; cap >= MinComponent; cap--)
        {
            // Cleaning a shortened name can add "_" to a reserved one, so the total is checked after it.
            var capped = components.Select(p => p.Length > cap ? CleanComponent(Truncate(p, cap), cap) : p).ToList();
            if (Total(capped) <= MaxPath) return capped;
        }
        throw new PathTooLongException($"The library folder {root} leaves too little room for file names.");
    }

    /// <summary><paramref name="path"/>, or "name (2).ext", "name (3).ext"… if it is taken.</summary>
    public static string Unused(string path, Func<string, bool>? exists = null)
    {
        exists ??= p => File.Exists(p) || Directory.Exists(p);
        if (!exists(path)) return path;
        string dir = Path.GetDirectoryName(path) ?? "", stem = Path.GetFileNameWithoutExtension(path), ext = Path.GetExtension(path);
        for (int n = 2; ; n++)
        {
            string candidate = Path.Combine(dir, $"{stem} ({n}){ext}");
            if (!exists(candidate)) return candidate;
        }
    }
}
