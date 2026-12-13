using System.Globalization;
using System.Text;
using TrackTap.Core.Tagging;

namespace TrackTap.Core.Library;

/// <summary>
/// Where a song goes in the library (docs/architecture.md, "File naming"). A template is text with <c>{field}</c>
/// placeholders, where <c>\</c> separates folders:
/// <list type="bullet">
/// <item><c>{track:00}</c> formats a number;</item>
/// <item><c>[...]</c> is left out when a field inside it is empty;</item>
/// <item><c>|</c> separates alternatives; the first whose fields (outside brackets) all have values is used.</item>
/// </list>
/// Fields: title, artist, album, albumartist, track, tracks, disc, discs, year, genre. <c>{disc}</c> has a value
/// only on an album of more than one disc; <c>{title}</c> is "Unknown" when the player gave none.
/// </summary>
public sealed class PathTemplate
{
    public const string DefaultLibrary = @"{albumartist}\{album}\[{disc}-]{track:00} {title} | {artist}\{album}\{title} | {artist} - {title} | {title}";

    /// <summary>Every song in the library folder itself, named "Artist - Title" with all the artists the player shows.</summary>
    public const string FlatLibrary = @"{artist} - {title} | {title}";

    public const string DefaultIncomplete = @"_Incomplete\{artist} - {title} | _Incomplete\{title}";

    public const string UnknownTitle = "Unknown";

    private static readonly Lazy<PathTemplate> Default = new(() => Parse(DefaultLibrary));
    private static readonly Lazy<PathTemplate> DefaultForIncomplete = new(() => Parse(DefaultIncomplete));

    private static readonly HashSet<string> Fields = new(StringComparer.OrdinalIgnoreCase)
    {
        "title", "artist", "album", "albumartist", "track", "tracks", "disc", "discs", "year", "genre",
    };

    private abstract record Node;

    private sealed record Literal(string Text) : Node;

    private sealed record Field(string Name, string? Format) : Node;

    private sealed record Optional(List<Node> Nodes) : Node;

    private readonly List<List<Node>> _alternatives;

    private PathTemplate(string text, List<List<Node>> alternatives)
    {
        Text = text;
        _alternatives = alternatives;
    }

    public string Text { get; }

    public override string ToString() => Text;

    /// <summary>Parses a template; throws <see cref="FormatException"/> saying what is wrong.</summary>
    public static PathTemplate Parse(string text)
    {
        var alternatives = new List<List<Node>>();
        int at = 0;
        while (true)
        {
            var nodes = ParseSequence(text, ref at, inOptional: false);
            Trim(nodes);
            if (nodes.Count == 0) throw new FormatException($"The template \"{text}\" has an empty alternative.");
            alternatives.Add(nodes);
            if (at >= text.Length) break;
            at++; // past '|'
        }
        return new PathTemplate(text, alternatives);
    }

    /// <summary>
    /// The names a song gets: from this template, or, if none of its alternatives has all its fields (a custom
    /// template using {track} without the lookup, say), from the default template, so songs don't all become "Unknown".
    /// </summary>
    public IReadOnlyList<string> NamesFor(SongTags tags, bool incomplete = false) =>
        Render(tags) ?? (incomplete ? DefaultForIncomplete : Default).Value.Render(tags) ?? [UnknownTitle];

    /// <summary>
    /// The folder names and file name (without extension) for these tags, each cleaned for Windows, from the first
    /// alternative that has all its fields; null if none has.
    /// </summary>
    public IReadOnlyList<string>? Render(SongTags tags)
    {
        foreach (var alternative in _alternatives)
        {
            var text = new StringBuilder();
            if (!RenderNodes(alternative, tags, text)) continue;
            var parts = text.ToString().Split('\\', StringSplitOptions.RemoveEmptyEntries)
                .Select(p => FileNames.CleanComponent(p)).ToList();
            if (parts.Count > 0) return parts;
        }
        return null;
    }

    private static bool RenderNodes(List<Node> nodes, SongTags tags, StringBuilder text)
    {
        foreach (var node in nodes)
        {
            switch (node)
            {
                case Literal literal:
                    text.Append(literal.Text);
                    break;
                case Field field:
                    string value = Value(field, tags);
                    if (value.Length == 0) return false;
                    text.Append(value);
                    break;
                case Optional optional:
                    var inner = new StringBuilder();
                    if (RenderNodes(optional.Nodes, tags, inner)) text.Append(inner);
                    break;
            }
        }
        return true;
    }

    /// <summary>A field's value, cleaned so it can't add a folder or a forbidden character; "" if unknown.</summary>
    private static string Value(Field field, SongTags tags)
    {
        string Number(int? n) => n is { } v && v > 0 ? v.ToString(field.Format ?? "0", CultureInfo.InvariantCulture) : "";
        string value = field.Name.ToLowerInvariant() switch
        {
            "title" => tags.Title.Trim().Length > 0 ? tags.Title : UnknownTitle,
            "artist" => tags.Artist,
            "album" => tags.Album,
            "albumartist" => tags.AlbumArtist,
            "track" => Number(tags.TrackNumber),
            "tracks" => Number(tags.TrackCount),
            "disc" => tags.DiscCount is > 1 ? Number(tags.DiscNumber) : "",
            "discs" => Number(tags.DiscCount),
            "year" => Number(tags.Year),
            "genre" => tags.Genre,
            _ => "",
        };
        return FileNames.CleanField(value);
    }

    private static List<Node> ParseSequence(string text, ref int at, bool inOptional)
    {
        var nodes = new List<Node>();
        var literal = new StringBuilder();
        void Flush()
        {
            if (literal.Length == 0) return;
            nodes.Add(new Literal(literal.ToString()));
            literal.Clear();
        }
        while (at < text.Length)
        {
            char c = text[at];
            if (c == '|')
            {
                if (inOptional) throw new FormatException($"\"|\" inside [...] at position {at + 1} of \"{text}\".");
                break;
            }
            if (c == ']')
            {
                if (!inOptional) throw new FormatException($"Unmatched \"]\" at position {at + 1} of \"{text}\".");
                break;
            }
            if (c == '}') throw new FormatException($"Unmatched \"}}\" at position {at + 1} of \"{text}\".");
            if (c == '{')
            {
                int close = text.IndexOf('}', at);
                if (close < 0) throw new FormatException($"Unclosed \"{{\" at position {at + 1} of \"{text}\".");
                string inside = text[(at + 1)..close];
                int colon = inside.IndexOf(':');
                string name = (colon < 0 ? inside : inside[..colon]).Trim();
                string? format = colon < 0 ? null : inside[(colon + 1)..];
                if (!Fields.Contains(name)) throw new FormatException($"Unknown field \"{{{name}}}\" in \"{text}\"; the fields are {string.Join(", ", Fields)}.");
                Flush();
                nodes.Add(new Field(name, format));
                at = close + 1;
                continue;
            }
            if (c == '[')
            {
                Flush();
                at++;
                var inner = ParseSequence(text, ref at, inOptional: true);
                if (at >= text.Length || text[at] != ']') throw new FormatException($"Unclosed \"[\" in \"{text}\".");
                at++;
                nodes.Add(new Optional(inner));
                continue;
            }
            literal.Append(c == '/' ? '\\' : c);
            at++;
        }
        Flush();
        return nodes;
    }

    /// <summary>Removes the spaces around "|" that make a template readable.</summary>
    private static void Trim(List<Node> nodes)
    {
        if (nodes.Count > 0 && nodes[0] is Literal first) nodes[0] = first with { Text = first.Text.TrimStart() };
        if (nodes.Count > 0 && nodes[^1] is Literal last) nodes[^1] = last with { Text = last.Text.TrimEnd() };
        nodes.RemoveAll(n => n is Literal { Text.Length: 0 });
    }
}
