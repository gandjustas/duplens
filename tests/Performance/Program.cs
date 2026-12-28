using System.Diagnostics;
using System.Globalization;
using DupLens.Core;
using DupLens.Embeddings;
using DupLens.Reporting;
using DupLens.Roslyn;
using DupLens.Storage;

// Measures every stage after extraction on an index left by "duplens --index".
// Usage: Performance <index.db> [--profile default] [--semantic] [--search blocked|reference] [--threads n] [--cold]
//        [--formats json,html,...] [--out dir] [--baselines a.json,b.json]
Console.OutputEncoding = System.Text.Encoding.UTF8;
string Option(string name, string fallback) => Array.IndexOf(args, name) is var i and >= 0 ? args[i + 1] : fallback;
if (args.Length == 0 || !File.Exists(args[0]))
{
    Console.Error.WriteLine("Usage: Performance <index.db> [--profile strict|default|lenient] [--semantic] [--search blocked|reference] [--threads n] [--cold] [--formats json,html,sarif,text] [--out dir]");
    return 3;
}
string outDir = Path.GetFullPath(Option("--out", "artifacts/performance"));
Directory.CreateDirectory(outDir);
var profile = DetectionProfile.ByName(Option("--profile", "default"))!;
bool semantic = args.Contains("--semantic", StringComparer.Ordinal);

// Work on a copy: opening an index of another schema version clears it.
string index = Path.Combine(outDir, "index-copy.db");
File.Copy(args[0], index, overwrite: true);

using var process = Process.GetCurrentProcess();
var clock = new Stopwatch();
async Task<T> StageAsync<T>(string name, Func<Task<T>> action)
{
    long allocated = GC.GetTotalAllocatedBytes();
    clock.Restart();
    T value = await action();
    clock.Stop();
    process.Refresh();
    Console.WriteLine($"{name,-14} {clock.Elapsed.TotalSeconds,8:F2} s  alloc {(GC.GetTotalAllocatedBytes() - allocated) / 1048576.0,9:F0} MB  peak {process.PeakWorkingSet64 / 1048576.0,7:F0} MB");
    return value;
}

using var cache = new SqliteUnitCache(index);
if (cache.GetMeta("fingerprint") is not { } fingerprint)
{
    Console.Error.WriteLine("The index is empty or was written by another version of DupLens.");
    return 3;
}
var batch = await StageAsync("load units", () => Task.FromResult(cache.TryLoad(fingerprint, ShapeNormalizer.Version)!));
Console.WriteLine($"  {batch.Units.Count} units, {batch.ProjectsAnalyzed} projects");

var options = new ScanOptions("", Tests: TestsMode.Include, Semantic: semantic, EmbedScope: EmbedScope.All, Profile: profile);
var warnings = new List<string>();
var families = await StageAsync("group T1-T3", () => Task.FromResult(
    DuplicateGrouper.Group(batch.Units, options.Tests, profile, batch.ProjectReferences, batch.LinkedSources, warnings: warnings)));

var outcome = new SemanticResult(families, SemanticStatus.Disabled);
if (semantic)
{
    using var embedder = new OllamaEmbedder(options.OllamaUrl, options.Model, options.Dims);
    using var vectors = new VectorCache(index);
    if (args.Contains("--cold", StringComparer.Ordinal)) vectors.Clear();
    ICandidateSearch search = Option("--search", "blocked") switch
    {
        "reference" => new ReferenceSearch(),
        "blocked" => new BlockedSearch(Option("--threads", "") is { Length: > 0 } threads ? int.Parse(threads, CultureInfo.InvariantCulture) : null),
        var unknown => throw new ArgumentException($"Unknown search {unknown}", nameof(args)),
    };
    var stage = new SemanticStage(embedder, vectors, search);
    outcome = await StageAsync("semantic T4", () => stage.AnalyzeAsync(batch, families, options, CancellationToken.None));
    foreach (string line in ReportMessages.Semantic(new ScanResult([], 0, 0, 0, TimeSpan.Zero, true, "", [], [], SemanticStatus: outcome.Status, SemanticWarning: outcome.Warning, T4Diag: outcome.Diagnostics, SemanticScopes: outcome.Scopes)))
        Console.WriteLine("  " + line);
}
families = await StageAsync("rank", () => Task.FromResult(Recommendations.Rank(DuplicateGrouper.MergeDivergent(outcome.Families))));
foreach (var (stage, elapsed) in StageClock.Snapshot())
    Console.WriteLine($"  {stage,-22} {elapsed.TotalSeconds,8:F2} s");
Console.WriteLine($"  {families.Count} families, {families.Sum(f => f.Members.Count)} members, {families.Sum(f => f.Edges?.Count ?? 0)} edges, T4 {outcome.Status} {outcome.Warning}");
foreach (string warning in warnings) Console.WriteLine("  " + warning);

// The same findings must get the same CI verdicts from every baseline file of one scan.
string? verdicts = null;
foreach (string baseline in Option("--baselines", "").Split(',', StringSplitOptions.RemoveEmptyEntries))
{
    var compared = await StageAsync("compare", () => Task.FromResult(FamilyComparison.Compare(baseline, families)));
    string current = string.Join('\n', compared.Select(f => $"{f.Change} {f.BlocksNewCode} {string.Join('|', f.AddedMembers ?? [])}"));
    Console.WriteLine($"  {string.Join(", ", compared.CountBy(f => f.Change).Select(c => $"{c.Key} {c.Value}"))}, blocking {compared.Count(f => f.BlocksNewCode)}" +
        (verdicts is null ? "" : verdicts == current ? ", same verdicts" : ", DIFFERENT verdicts"));
    verdicts ??= current;
}

var result = new ScanResult(families, batch.Units.Count, batch.FilesAnalyzed, batch.ProjectsAnalyzed, TimeSpan.Zero, true,
    batch.LoaderUsed, warnings, [], SemanticStatus: outcome.Status, SemanticWarning: outcome.Warning, T4Diag: outcome.Diagnostics, SemanticScopes: outcome.Scopes);
var console = Console.Out;
foreach (string format in Option("--formats", "json").Split(','))
{
    IReportWriter writer = format switch
    {
        "json" => new JsonReportWriter(),
        "html" => new HtmlReportWriter(),
        "sarif" => new SarifReportWriter(),
        "text" => new TextReportWriter(),
        _ => throw new ArgumentException($"Unknown format {format}", nameof(args)),
    };
    await StageAsync("write " + format, async () =>
    {
        if (format == "text") Console.SetOut(TextWriter.Null);
        await writer.WriteAsync(result, outDir, CancellationToken.None);
        Console.SetOut(console);
        return 0;
    });
    string file = Path.Combine(outDir, "duplens-report." + (format == "text" ? "txt" : format));
    Console.WriteLine($"  {new FileInfo(file).Length:N0} bytes");
}
return 0;
