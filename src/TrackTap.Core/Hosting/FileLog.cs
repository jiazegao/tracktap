using System.Globalization;
using System.Text;

namespace TrackTap.Core.Hosting;

/// <summary>The app's log: one file a day (app-YYYYMMDD.log), one line per event, written from any thread.</summary>
public sealed class FileLog : IDisposable
{
    private readonly string _directory;
    private readonly Func<DateTime> _now;
    private readonly object _lock = new();
    private StreamWriter? _writer;
    private DateOnly _day;

    /// <param name="now">For tests: the clock (local time).</param>
    public FileLog(string directory, Func<DateTime>? now = null)
    {
        _directory = directory;
        _now = now ?? (() => DateTime.Now);
    }

    /// <summary>Today's file.</summary>
    public string CurrentFile => Path.Combine(_directory, $"app-{DateOnly.FromDateTime(_now()):yyyyMMdd}.log");

    public void Write(string message)
    {
        lock (_lock)
        {
            try
            {
                var now = _now();
                var day = DateOnly.FromDateTime(now);
                if (_writer is null || day != _day)
                {
                    _writer?.Dispose();
                    Directory.CreateDirectory(_directory);
                    _writer = new StreamWriter(Path.Combine(_directory, $"app-{day:yyyyMMdd}.log"), append: true, new UTF8Encoding(false)) { AutoFlush = true };
                    _day = day;
                }
                _writer.WriteLine($"{now.ToString("HH:mm:ss.fff", CultureInfo.InvariantCulture)}  {message.ReplaceLineEndings(" | ")}");
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // Logging must never take the app down; the next line tries again.
                _writer?.Dispose();
                _writer = null;
            }
        }
    }

    /// <summary>Deletes the log files from before the last <paramref name="days"/> days, by the date in their names.</summary>
    /// <returns>How many were deleted.</returns>
    public int Prune(int days = 30)
    {
        if (!Directory.Exists(_directory)) return 0;
        var oldest = DateOnly.FromDateTime(_now()).AddDays(-days);
        int deleted = 0;
        foreach (string file in Directory.EnumerateFiles(_directory, "app-*.log"))
        {
            string stem = Path.GetFileNameWithoutExtension(file);
            if (!DateOnly.TryParseExact(stem.AsSpan(4), "yyyyMMdd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var day) || day >= oldest)
                continue;
            try
            {
                File.Delete(file);
                deleted++;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // Try again next time.
            }
        }
        return deleted;
    }

    public void Dispose()
    {
        lock (_lock)
        {
            _writer?.Dispose();
            _writer = null;
        }
    }
}

/// <summary>
/// Logs how a job goes that is tried again every few seconds: a failure once rather than at every try, again if it
/// changes, and the first success after it.
/// </summary>
/// <param name="job">What is tried, as the start of a sentence: "Reading the app list".</param>
public sealed class RetryLog(FileLog? log, string job)
{
    private string? _failure;

    public void Failed(Exception ex)
    {
        string failure = $"{ex.GetType().Name}: {ex.Message}";
        if (failure != _failure) log?.Write($"{job} failed; it is tried again. {ex}");
        _failure = failure;
    }

    public void Worked()
    {
        if (_failure is not null) log?.Write($"{job} works again");
        _failure = null;
    }
}
