using System.Globalization;

namespace TrackTap.Cli;

public sealed class ArgException(string message) : Exception(message);

/// <summary>Minimal "--key value" / "--flag" parser. Keys may repeat (for example --file a --file b).</summary>
public sealed class Args
{
    private readonly Dictionary<string, List<string>> _values = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _flags = new(StringComparer.OrdinalIgnoreCase);

    public Args(IEnumerable<string> raw)
    {
        var tokens = raw.ToList();
        for (int i = 0; i < tokens.Count; i++)
        {
            string token = tokens[i];
            if (!token.StartsWith("--", StringComparison.Ordinal))
                throw new ArgException($"unexpected argument '{token}'");
            string key = token[2..];
            if (i + 1 < tokens.Count && !tokens[i + 1].StartsWith("--", StringComparison.Ordinal))
            {
                if (!_values.TryGetValue(key, out var list)) _values[key] = list = [];
                list.Add(tokens[++i]);
            }
            else
            {
                _flags.Add(key);
            }
        }
    }

    public bool Flag(string key) => _flags.Contains(key);

    public string? Get(string key) => _values.TryGetValue(key, out var list) ? list[^1] : null;

    public IReadOnlyList<string> GetAll(string key) => _values.TryGetValue(key, out var list) ? list : [];

    public string Require(string key) => Get(key) ?? throw new ArgException($"--{key} is required");

    public int GetInt(string key, int fallback)
    {
        string? text = Get(key);
        if (text is null) return fallback;
        return int.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out int value)
            ? value
            : throw new ArgException($"--{key} expects a whole number, not '{text}'");
    }

    public double GetDouble(string key, double fallback)
    {
        string? text = Get(key);
        if (text is null) return fallback;
        return double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out double value)
            ? value
            : throw new ArgException($"--{key} expects a number, not '{text}'");
    }

    /// <summary>Parses "1-4", "1,3,5", "2-3,6" or "all" into track ids.</summary>
    public static IReadOnlyList<int> ParseIdList(string text, IReadOnlyList<int> all)
    {
        if (text.Equals("all", StringComparison.OrdinalIgnoreCase)) return all;
        var ids = new List<int>();
        foreach (string part in text.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            string[] range = part.Split('-', 2);
            if (!int.TryParse(range[0], CultureInfo.InvariantCulture, out int from))
                throw new ArgException($"bad track list '{text}'");
            int to = from;
            if (range.Length == 2 && !int.TryParse(range[1], CultureInfo.InvariantCulture, out to))
                throw new ArgException($"bad track list '{text}'");
            for (int id = from; id <= to; id++) ids.Add(id);
        }
        return ids;
    }
}
