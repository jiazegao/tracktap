using System.Text;
using System.Text.Json.Nodes;

namespace TrackTap.Core.Storage;

/// <summary>
/// A session's events.jsonl: one JSON object per line, each with "t" (QPC time, 100 ns), "utc" and "type", plus
/// fields for that type. Lines are appended and flushed with the audio, so a crash leaves every complete line.
/// </summary>
public sealed class SessionEventLog : IDisposable
{
    public const string FileName = "events.jsonl";

    private readonly StreamWriter _writer;
    private bool _disposed;

    public SessionEventLog(string path)
    {
        Path = path;
        var stream = new FileStream(path, FileMode.Append, FileAccess.Write, FileShare.Read | FileShare.Delete);
        _writer = new StreamWriter(stream, new UTF8Encoding(false)) { NewLine = "\n" };
    }

    public string Path { get; }

    public void Write(string type, long hns, JsonObject? fields = null)
    {
        var line = new JsonObject
        {
            ["t"] = hns,
            ["utc"] = DateTimeOffset.UtcNow.ToString("O"),
            ["type"] = type,
        };
        if (fields is not null)
        {
            foreach (var (key, value) in fields)
                line[key] = value?.DeepClone();
        }
        _writer.WriteLine(line.ToJsonString());
    }

    public void Flush() => _writer.Flush();

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _writer.Dispose();
    }

    /// <summary>Reads every complete line; a torn last line is ignored.</summary>
    public static List<JsonObject> ReadAll(string path)
    {
        var result = new List<JsonObject>();
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        using var reader = new StreamReader(stream, Encoding.UTF8);
        while (reader.ReadLine() is { } line)
        {
            if (line.Length == 0) continue;
            try
            {
                if (JsonNode.Parse(line) is JsonObject obj) result.Add(obj);
            }
            catch (System.Text.Json.JsonException)
            {
                // A line cut short by a crash.
            }
        }
        return result;
    }
}
