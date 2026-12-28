using System.Diagnostics;
using System.Globalization;
using DupLens.CandidateSearchBench;
using DupLens.Core;
using DupLens.Embeddings;
using DupLens.Roslyn;
using DupLens.Storage;

// Compares ways to search for T4 candidates on an index with vectors left by "duplens --semantic --index".
// Usage: CandidateSearch <index.db> [--profile default] [--searches blocked,gpu,hnsw] [--hnsw 32:64,128:256] [--methods n]
Console.OutputEncoding = System.Text.Encoding.UTF8;
string Option(string name, string fallback) => Array.IndexOf(args, name) is var i and >= 0 ? args[i + 1] : fallback;
if (args.Length == 0 || !File.Exists(args[0]))
{
    Console.Error.WriteLine("Usage: CandidateSearch <index.db> [--profile strict|default|lenient] [--searches blocked,gpu,hnsw] [--hnsw k:ef,...] [--methods n]");
    return 3;
}
string index = Path.Combine(Path.GetTempPath(), "duplens-search-" + Guid.NewGuid().ToString("N") + ".db");
File.Copy(args[0], index); // opening an index of another schema version clears it
try
{
    var profile = DetectionProfile.ByName(Option("--profile", "default"))!;
    var names = Option("--searches", "blocked,gpu,hnsw").Split(',');
    var searches = new List<ICandidateSearch>();
    if (names.Contains("blocked", StringComparer.Ordinal)) searches.Add(new BlockedSearch());
    if (names.Contains("gpu", StringComparer.Ordinal)) searches.Add(new GpuSearch());
    if (names.Contains("hnsw", StringComparer.Ordinal))
        searches.AddRange(Option("--hnsw", "32:64,128:256").Split(',').Select(p => p.Split(':'))
            .Select(p => new HnswSearch(int.Parse(p[0], CultureInfo.InvariantCulture), int.Parse(p[1], CultureInfo.InvariantCulture))));

    var options = new ScanOptions("", Tests: TestsMode.Include, Semantic: true, EmbedScope: EmbedScope.All, Profile: profile);
    using var cache = new SqliteUnitCache(index);
    using var vectors = new VectorCache(index);
    using var embedder = new OllamaEmbedder(options.OllamaUrl, options.Model, options.Dims);
    var batch = cache.TryLoad(cache.GetMeta("fingerprint")!, ShapeNormalizer.Version)!;
    int methods = int.Parse(Option("--methods", "0"), CultureInfo.InvariantCulture);
    if (methods > 0)
    {
        MeasureOnly(vectors.LoadAll(embedder.ModelId).OrderBy(v => v.Key, StringComparer.Ordinal).Select(v => v.Value).ToArray(), methods);
        return 0;
    }

    var families = DuplicateGrouper.Group(batch.Units, options.Tests, profile, batch.ProjectReferences, batch.LinkedSources);
    HashSet<(int, int)>? allPairs = null;
    HashSet<string>? allConfirmed = null;
    foreach (var search in searches)
    {
        Console.WriteLine(search.Name);
        var recorder = new Recorder(search);
        var stage = new SemanticStage(embedder, vectors, recorder);
        var result = await stage.AnalyzeAsync(batch, families, options, CancellationToken.None);
        var pairs = recorder.Pairs.Select(p => (p.A, p.B)).ToHashSet();
        var confirmed = result.Families.Where(f => f.Kind == CloneKind.SemanticT4)
            .SelectMany(f => (f.Edges ?? []).Select(e => string.Join('\n', new[] { e.A, e.B }.Order(StringComparer.Ordinal)))).ToHashSet(StringComparer.Ordinal);
        Console.WriteLine($"  {recorder.Elapsed.TotalSeconds:F2} s, {pairs.Count} candidates, {confirmed.Count} confirmed T4 pairs");
        if (allPairs is null)
        {
            (allPairs, allConfirmed) = (pairs, confirmed);
            continue;
        }
        var lost = allConfirmed!.Except(confirmed, StringComparer.Ordinal).ToList();
        static bool AcrossProjects(string pair) => pair.Split('\n') is var ends && MemberId.Split(ends[0]).Project != MemberId.Split(ends[1]).Project;
        Console.WriteLine($"  against {searches[0].Name}: candidates lost {allPairs.Except(pairs).Count()} of {allPairs.Count}, extra {pairs.Except(allPairs).Count()}; " +
            $"confirmed lost {lost.Count} of {allConfirmed!.Count}, between projects {lost.Count(AcrossProjects)} of {allConfirmed.Count(AcrossProjects)}");
    }
    foreach (var search in searches.OfType<IDisposable>()) search.Dispose();

    // Time on a larger solution: the same vectors repeated with noise that keeps neighbours but adds few candidates.
    void MeasureOnly(float[][] source, int count)
    {
        var random = new Random(1);
        var rows = Enumerable.Range(0, count).Select(i => i < source.Length ? source[i]
            : SemanticMatcher.Normalize(source[i % source.Length].Select(x => x + (float)(random.NextDouble() - 0.5) * 0.12f).ToArray())).ToArray();
        foreach (var search in searches)
        {
            var clock = Stopwatch.StartNew();
            int found = search.Find(rows, profile.CosCandidateGate, CancellationToken.None).Count;
            Console.WriteLine($"{search.Name}: {count} vectors, {clock.Elapsed.TotalSeconds:F2} s, {found} candidates");
        }
    }
    return 0;
}
finally
{
    Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
    File.Delete(index);
}

namespace DupLens.CandidateSearchBench
{
    internal sealed class Recorder(ICandidateSearch inner) : ICandidateSearch
    {
        public TimeSpan Elapsed { get; private set; }
        public IReadOnlyList<CandidatePair> Pairs { get; private set; } = [];
        public string Name => inner.Name;

        public IReadOnlyList<CandidatePair> Find(IReadOnlyList<float[]?> vectors, double minCos, CancellationToken ct)
        {
            var clock = Stopwatch.StartNew();
            Pairs = inner.Find(vectors, minCos, ct);
            Elapsed = clock.Elapsed;
            return Pairs;
        }
    }
}
