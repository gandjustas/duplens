using System.CommandLine;
using System.CommandLine.Help;
using DupLens.Core;
using DupLens.Embeddings;
using DupLens.Reporting;
using DupLens.Roslyn;
using DupLens.Storage;
using Spectre.Console;

namespace DupLens.Cli;

/// <summary>Command tree of the duplens tool. Program.cs only calls it.</summary>
public static class CliApp
{
    public const int Clean = 0, Findings = 1, PartialLoad = 2, Failed = 3;

    /// <summary>Program.cs reads it before parsing, because help needs it too.</summary>
    public static Option<string?> Lang { get; } = new("--lang") { Recursive = true };

    /// <summary>A wrong command line is a failure, not a finding: System.CommandLine alone returns 1 for it.</summary>
    public static async Task<int> RunAsync(IReadOnlyList<string> args)
    {
        var parsed = Build().Parse(args);
        int code = await parsed.InvokeAsync();
        return parsed.Errors.Count > 0 ? Failed : code;
    }

    public static RootCommand Build()
    {
        Lang.Description = Strings.Option_Lang;
        var root = new RootCommand(Strings.Command_Root) { Lang };
        var options = new ScanCommandLine();
        options.AddTo(root);
        root.SetAction((parsed, ct) => parsed.Tokens.Count == 0 || parsed.Tokens.All(t => t.Value == Lang.Name || t.Value == parsed.GetValue(Lang))
            ? Task.FromResult(new HelpAction().Invoke(parsed))
            : ScanAsync(options, parsed, ct));

        // The only command before 0.12, kept for scripts.
        var scan = new Command("scan", Strings.Command_Root) { Hidden = true };
        var scanOptions = new ScanCommandLine();
        scanOptions.AddTo(scan);
        scan.SetAction((parsed, ct) => ScanAsync(scanOptions, parsed, ct));

        root.Add(CiCommand.Build());
        root.Add(ConfigCommand.Build());
        root.Add(BuildCacheCommand());
        root.Add(scan);
        return root;
    }

    private static Task<int> ScanAsync(ScanCommandLine options, ParseResult parsed, CancellationToken ct) =>
        GuardAsync(async guard =>
        {
            var settings = guard.Settings = options.Resolve(parsed);
            Notify(settings.Notices);
            var result = await RunScannerAsync(settings, ct);
            if (settings.BaselinePath is { } baseline)
                result = result with { Families = FamilyComparison.Compare(baseline, result.Families) };
            else if (settings.FailOn == FailOnPolicy.Actionable)
                result = result with { Families = FamilyComparison.WithoutBaseline(result.Families) };
            await WriteAsync(result, settings, new TextReportWriter(), ct);

            if (settings.StrictLoad && result.LoadIssues is { Count: > 0 }) return PartialLoad;
            return result.Families.Any(result.Fails) ? Findings : Clean;
        }, ct);

    /// <summary>State of a run that error messages need.</summary>
    internal sealed class Guard
    {
        public ScanSettings? Settings { get; set; }
    }

    /// <summary>Turns every failure into a message and an exit code.</summary>
    internal static async Task<int> GuardAsync(Func<Guard, Task<int>> action, CancellationToken ct)
    {
        var guard = new Guard();
        try
        {
            return await action(guard);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            AnsiConsole.MarkupLine($"[yellow]{Strings.Cancelled}[/]");
            return Failed;
        }
        catch (Exception ex)
        {
            await Console.Error.WriteLineAsync(Strings.Error.With(ex.Message));
            if (guard.Settings is { Verbose: true }) AnsiConsole.WriteException(ex);
            return Failed;
        }
    }

    internal static void Notify(IEnumerable<string> notices)
    {
        foreach (string notice in notices)
            AnsiConsole.MarkupLine($"[yellow]{Markup.Escape(notice)}[/]");
    }

    internal static async Task WriteAsync(ScanResult result, ScanSettings settings, IReportWriter text, CancellationToken ct)
    {
        StateFolder.Prepare(settings.OutDir);
        var writers = new[]
        {
            text, new ConsoleReportWriter(), new JsonReportWriter(settings.JsonDetails), new SarifReportWriter(), new HtmlReportWriter(),
        };
        foreach (var writer in writers.Where(w => settings.Formats.Contains(w.Format)))
            using (StageClock.Measure("report:" + writer.Format))
                await writer.WriteAsync(result, settings.OutDir, ct);
        if (settings.Verbose) PrintDiagnostics(result);
    }

    internal static async Task<ScanResult> RunScannerAsync(ScanSettings settings, CancellationToken ct)
    {
        StageClock.Reset();
        if (!settings.NoCache) StateFolder.Prepare(settings.IndexPath);
        var result = await ScanCoreAsync(settings, ct);
        if (result.SemanticWarning is { } warning)
            await Console.Error.WriteLineAsync(Strings.Warning.With(warning));
        return result with { FailOn = settings.FailOn, Informational = settings.Informational };
    }

    private static async Task<ScanResult> ScanCoreAsync(ScanSettings settings, CancellationToken ct)
    {
        var options = settings.Options;
        using var roslyn = new RoslynUnitSource();
        using var cache = settings.NoCache ? null : new SqliteUnitCache(settings.IndexPath);
        IUnitSource source = cache is null ? roslyn : new CachedUnitSource(roslyn, cache, ShapeNormalizer.Version);
        if (!options.Semantic) return await new Scanner(source).RunAsync(options, ct);

        using var embedder = new OllamaEmbedder(options.OllamaUrl, options.Model, options.Dims);
        using var vectors = new VectorCache(settings.NoCache ? null : settings.IndexPath);
        return await new Scanner(source, new SemanticStage(embedder, vectors)).RunAsync(options, ct);
    }

    private static void PrintDiagnostics(ScanResult result)
    {
        foreach (var (stage, elapsed) in StageClock.Snapshot())
            AnsiConsole.MarkupLine($"[grey]time:[/] {stage,-24} {elapsed.TotalSeconds,8:F2}s");
        foreach (string d in result.LoadDiagnostics)
            AnsiConsole.MarkupLine($"[grey]load:[/] {Markup.Escape(d)}");
        foreach (var issue in result.LoadIssues ?? [])
            AnsiConsole.MarkupLine($"[grey]load:[/] {issue.Kind} {Markup.Escape($"{issue.Project} {issue.Message}")}");
        if (result.T4Diag is not { } t4) return;
        AnsiConsole.MarkupLine($"[grey]{Markup.Escape(Strings.T4_Counters.With(t4.PairsConsidered, t4.Accepted, t4.NoPartner, t4.BelowCosCandidate, t4.GateCos,
            t4.GateStructOrApi, t4.GateMinStruct, t4.ApiDisjoint, t4.BehaviorDivergent, t4.NoVector))}[/]");
        foreach (string example in t4.Examples ?? [])
            AnsiConsole.MarkupLine($"[grey]{Markup.Escape(Strings.T4_Example.With(example))}[/]");
    }

    private static Command BuildCacheCommand()
    {
        var command = new Command("cache", Strings.Command_Cache);
        command.Add(CacheAction("stats", Strings.Command_CacheStats, cache =>
        {
            var (units, bytes) = cache.Stats();
            Console.WriteLine(Strings.Cache_Stats.With(units, bytes / 1024.0));
        }));
        command.Add(CacheAction("clear", Strings.Command_CacheClear, cache =>
        {
            cache.Clear();
            Console.WriteLine(Strings.Cache_Cleared);
        }));
        return command;
    }

    private static Command CacheAction(string name, string description, Action<SqliteUnitCache> action)
    {
        var path = new Argument<string>("path") { DefaultValueFactory = _ => ".", Description = Strings.Option_CachePath };
        var index = new Option<string?>("--index") { Description = Strings.Option_CacheIndex };
        var command = new Command(name, description) { path, index };
        command.SetAction(parsed =>
        {
            string file = parsed.GetValue(index) ?? ScanCommandLine.DefaultIndexPath(FolderOf(parsed.GetValue(path)!));
            if (!File.Exists(file)) // opening would create an empty index in a wrong place
            {
                Notify([Strings.Cache_NoIndex.With(file)]);
                return Clean;
            }
            using var cache = new SqliteUnitCache(file);
            action(cache);
            return Clean;
        });
        return command;
    }

    /// <summary>The folder of a solution, or the folder itself.</summary>
    internal static string FolderOf(string path)
    {
        string full = Path.GetFullPath(path);
        return Directory.Exists(full) ? full : Path.GetDirectoryName(full)!;
    }
}
