using TrackTap.Core.Library;
using TrackTap.Core.Metadata;
using TrackTap.Core.Mp3;

namespace TrackTap.Cli;

/// <summary>The MP3 options record and split share: library, encoder, templates, incomplete songs, untitled recordings and the lookup.</summary>
public sealed class ExportArgs
{
    public const string Usage =
        "[--library dir] [--preset standard | --bitrate 128 | --vbr [5]] [--quality 2] [--quieter 0]\n" +
        "                        [--incomplete keep|discard] [--min-incomplete 0] [--untitled keep|discard]\n" +
        "                        [--flat | --template t] [--incomplete-template t]\n" +
        "                        [--lookup [--country us,cn] [--lookup-cache dir]]";

    private ExportArgs(ExportOptions options, ITunesLookupOptions? lookup, string description)
    {
        Options = options;
        LookupOptions = lookup;
        Description = description;
    }

    /// <summary>The exporter's options, without a lookup.</summary>
    public ExportOptions Options { get; }

    /// <summary>The lookup's options if --lookup was given; whoever uses them creates (and disposes) the lookup.</summary>
    public ITunesLookupOptions? LookupOptions { get; }

    /// <summary>One line saying where the MP3s go and how they are made.</summary>
    public string Description { get; }

    /// <summary>
    /// The encoder settings: --preset (see the presets command), or --bitrate for a constant bitrate, or --vbr for a
    /// VBR level; 128 kbps constant if none is given. --quality is LAME's -q; --quieter lowers the volume by that many dB.
    /// </summary>
    public static Mp3Settings EncoderFrom(Args a)
    {
        bool vbr = a.Flag("vbr") || a.Get("vbr") is not null;
        Mp3Settings encoder;
        if (a.Get("preset") is { } id)
        {
            if (vbr || a.Get("bitrate") is not null) throw new ArgException("--preset can't be combined with --bitrate or --vbr");
            encoder = (Mp3Presets.Find(id) ?? throw new ArgException($"--preset is one of: {string.Join(", ", Mp3Presets.All.Select(p => p.Id))}")).Settings;
        }
        else if (a.Flag("preset"))
        {
            throw new ArgException($"--preset needs a name: {string.Join(", ", Mp3Presets.All.Select(p => p.Id))}");
        }
        else
        {
            encoder = vbr ? Mp3Settings.Vbr(a.GetInt("vbr", 5)) : Mp3Settings.Cbr(a.GetInt("bitrate", 128));
        }
        if (a.Flag("quieter")) throw new ArgException($"--quieter needs a number of dB, 0 to {Mp3Settings.MaxQuieterDb}");
        encoder = encoder with { Quality = a.GetInt("quality", 2), QuieterDb = a.GetInt("quieter", 0) };
        try
        {
            encoder.Validate();
        }
        catch (ArgumentException ex)
        {
            throw new ArgException(ex.Message);
        }
        return encoder;
    }

    /// <summary>"High: VBR -V 2, about 190 kbps", or "custom: 160 kbps constant".</summary>
    public static string Name(Mp3Settings encoder) =>
        Mp3Presets.Matching(encoder) is { } preset ? $"{preset.Name}: {encoder.Describe()}" : $"custom: {encoder.Describe()}{(encoder.Quality == 2 ? "" : $", -q {encoder.Quality}")}";

    /// <param name="untitledName">What recordings without a track are named after: the recorded app's name.</param>
    public static ExportArgs From(Args a, string defaultLibrary, string? logPath, string? untitledName = null, Func<long, DateTimeOffset>? timeOf = null)
    {
        var encoder = EncoderFrom(a);
        var incomplete = (a.Get("incomplete") ?? "keep").ToLowerInvariant() switch
        {
            "keep" => IncompletePolicy.Keep,
            "discard" => IncompletePolicy.Discard,
            string other => throw new ArgException($"--incomplete is keep or discard, not '{other}'"),
        };
        bool keepUntitled = (a.Get("untitled") ?? "keep").ToLowerInvariant() switch
        {
            "keep" => true,
            "discard" => false,
            string other => throw new ArgException($"--untitled is keep or discard, not '{other}'"),
        };

        ITunesLookupOptions? lookup = null;
        string lookupText = "metadata lookup off";
        if (a.Flag("lookup"))
        {
            var countries = (a.Get("country") ?? ITunesLookup.DefaultCountry())
                .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).Select(c => c.ToLowerInvariant()).ToList();
            if (countries.Count == 0 || countries.Any(c => c.Length != 2 || !c.All(char.IsAsciiLetter)))
                throw new ArgException("--country takes two-letter storefront codes, such as us or us,cn");
            string cache = a.Get("lookup-cache") ?? Path.Combine("artifacts", "lookup-cache");
            lookup = new ITunesLookupOptions { Countries = countries, CacheDirectory = cache };
            lookupText = $"metadata lookup on (iTunes Search API, storefront {string.Join(", ", countries)}, cache {cache})";
        }

        string template = a.Get("template") ?? PathTemplate.DefaultLibrary;
        if (a.Flag("flat"))
        {
            if (a.Get("template") is not null) throw new ArgException("--flat can't be combined with --template");
            template = PathTemplate.FlatLibrary;
        }
        var options = new ExportOptions
        {
            LibraryDirectory = a.Get("library") ?? defaultLibrary,
            Encoder = encoder,
            Template = template,
            IncompleteTemplate = a.Get("incomplete-template") ?? PathTemplate.DefaultIncomplete,
            Incomplete = incomplete,
            MinimumIncompleteSeconds = a.GetDouble("min-incomplete", 0),
            KeepUntitled = keepUntitled,
            UntitledName = string.IsNullOrWhiteSpace(untitledName) ? ExportOptions.DefaultUntitledName : untitledName,
            TimeOf = timeOf,
            LogPath = logPath,
        };
        try
        {
            PathTemplate.Parse(options.Template);
            PathTemplate.Parse(options.IncompleteTemplate);
        }
        catch (FormatException ex)
        {
            throw new ArgException(ex.Message);
        }
        string description = $"MP3s ({Name(encoder)}; LAME {Mp3Encoder.LameVersion}) into {Path.GetFullPath(options.LibraryDirectory)}; " +
                             $"incomplete songs {(incomplete == IncompletePolicy.Keep ? "kept in _Incomplete" : "discarded")}; " +
                             $"sound without a track {(keepUntitled ? "kept as dated recordings" : "discarded")}; {lookupText}";
        return new ExportArgs(options, lookup, description);
    }

    /// <summary>One log line for a finished song.</summary>
    public static string Describe(ExportResult r) => r.Outcome switch
    {
        ExportOutcome.Written =>
            $"song #{r.Segment.Number} -> {r.RelativePath} ({r.Mp3!.Seconds:F1} s, {r.Mp3.Kbps:F0} kbps, " +
            $"{(r.Cover is null ? "no cover" : $"cover {r.Cover}")}; lookup {r.Lookup})",
        ExportOutcome.Discarded => $"song #{r.Segment.Number} discarded: {r.Detail}",
        _ => $"song #{r.Segment.Number} FAILED: {r.Detail}",
    };

    public static void Summarize(IReadOnlyList<ExportResult> results, Tee log)
    {
        int written = results.Count(r => r.Outcome == ExportOutcome.Written);
        int lookedUp = results.Count(r => r.Lookup.Status == LookupStatus.Matched);
        log.Line($"  MP3s                   {written} written, {results.Count(r => r.Outcome == ExportOutcome.Discarded)} discarded, " +
                 $"{results.Count(r => r.Outcome == ExportOutcome.Failed)} failed; {results.Sum(r => r.Path is not null && File.Exists(r.Path) ? new FileInfo(r.Path).Length : 0) / 1e6:F1} MB" +
                 (results.Any(r => r.Lookup.Status != LookupStatus.Off) ? $"; {lookedUp} matched by the lookup" : ""));
    }
}
