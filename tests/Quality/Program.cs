using System.Text.Json;
using System.Text.Json.Serialization;
using DupLens.Core;
using DupLens.Embeddings;
using DupLens.Roslyn;
using DupLens.Quality;

const string dir = "artifacts/quality";
var json = new JsonSerializerOptions(JsonSerializerDefaults.Web)
{
    Converters = { new JsonStringEnumConverter(), new Hash128JsonConverter() }
};
var cases = JsonSerializer.Deserialize<Case[]>(File.ReadAllText(dir + "/labels.json"), json)!;
using var source = new RoslynUnitSource();
Console.OutputEncoding = System.Text.Encoding.UTF8;
// Four one-line LINQ chains are shorter than the default 30 tokens; every other method passes the default as well.
var options = new ScanOptions(Path.GetFullPath(dir + "/Corpus.csproj"), MinTokens: 20, Semantic: true, EmbedScope: EmbedScope.All);
var batch = await source.ExtractAsync(options, CancellationToken.None);
var units = batch.Units.ToDictionary(u => u.Info.OwnerType.Split('.').Last(), StringComparer.Ordinal);
if (units.Count != 1003 || units.Values.Any(u => u.CanonicalText.Length == 0) || cases.Length != 976)
    throw new InvalidDataException($"Incomplete corpus: {units.Count} units, missing {string.Join(", ", cases.SelectMany(c => c.Ids.Select(id => c.Seed + id)).Except(units.Keys, StringComparer.Ordinal))}");
using var model = new OllamaEmbedder(options.OllamaUrl, options.Model, options.Dims);
using var cache = new VectorCache(dir + "/vectors.db");
if (!await model.HealthCheckAsync(CancellationToken.None)) throw new InvalidOperationException("Ollama unavailable");
var unique = units.Values.DistinctBy(u => u.CanonicalHash).ToList();
Console.WriteLine($"Units {units.Count}, vectors {unique.Count}, {model.ModelId}");
foreach (var chunk in unique.Where(u => cache.TryGet(u.CanonicalHash.ToHex(), model.ModelId) is null).Chunk(32))
{
    var vectors = await model.EmbedBatchAsync(chunk.Select(u => u.CanonicalText).ToArray(), CancellationToken.None);
    if (vectors.Count != chunk.Length || vectors.Any(v => v.Length != options.Dims || v.Any(x => !float.IsFinite(x))))
        throw new InvalidDataException("Invalid vectors");
    for (int i = 0; i < chunk.Length; i++) cache.Put(chunk[i].CanonicalHash.ToHex(), model.ModelId, vectors[i]);
}

var byHash = cache.LoadAll(model.ModelId);
string gates = GateReport.Build(cases, units, batch, u => byHash[u.CanonicalHash.ToHex()]);
File.WriteAllText(dir + "/gates.md", gates);
Console.WriteLine(gates);

var semantic = new SemanticStage(model, cache);
foreach (string profile in new[] { "strict", "default", "lenient" })
{
    var rows = new List<object>();
    foreach (var item in cases)
    {
        async Task<ScanResult> RunAsync(string ids)
        {
            var subset = batch with { Units = ids.Select(id => units[item.Seed + id]).ToList() };
            var opts = options with { Profile = DetectionProfile.ByName(profile) };
            var groups = DuplicateGrouper.Group(subset.Units, opts.Tests, opts.Profile,
                subset.ProjectReferences, subset.LinkedSources);
            var result = await semantic.AnalyzeAsync(subset, groups, opts, CancellationToken.None);
            if (result.Status != SemanticStatus.Completed) throw new InvalidDataException(result.Warning);
            return new ScanResult(Recommendations.Rank(DuplicateGrouper.MergeDivergent(result.Families)), ids.Length, 1, 1,
                TimeSpan.Zero, false, batch.LoaderUsed, [], [], SemanticStatus: result.Status, T4Diag: result.Diagnostics);
        }

        var scan = await RunAsync(item.Ids);
        var families = scan.Families;
        if (item.Kind == "CI")
        {
            var baseline = item.Before.Length == 0 ? scan with { Families = [] } : await RunAsync(item.Before);
            string path = dir + "/ci-base.json";
            File.WriteAllText(path, JsonSerializer.Serialize(new { tool = "DupLens", result = baseline }, json));
            families = FamilyComparison.Compare(path, families);
        }
        var keys = item.Ids.ToDictionary(id => {
            var info = units[item.Seed + id].Info;
            return MemberId.Of(info.ProjectName, info.SymbolKey);
        }, id => id, StringComparer.Ordinal);
        string Pair(string a, string b) => keys[a] < keys[b] ? $"{keys[a]}{keys[b]}" : $"{keys[b]}{keys[a]}";
        var logical = families.Where(Baseline.IsLogical).ToList();
        var edges = logical.SelectMany(f => f.Edges ?? []).Select(e => new { pair = Pair(e.A, e.B), e.Kind }).ToList();
        var extract = logical.SelectMany(f => f.ExactSubgroups ?? []).SelectMany(g =>
            g.Members.SelectMany((a, i) => g.Members.Skip(i + 1).Select(b => Pair(a, b)))).ToList();
        rows.Add(new { item, scan.T4Diag, edges, extract, block = families.Any(f => f.BlocksNewCode),
            priority = logical.Select(f => f.Priority).DefaultIfEmpty().Max(), review = logical.FirstOrDefault()?.Review });
    }
    File.WriteAllText($"{dir}/results-{profile}.json", JsonSerializer.Serialize(rows, json));
    Console.WriteLine($"{profile}: {rows.Count} completed");
}

namespace DupLens.Quality
{
    internal sealed record Case(string Seed, string Kind, string Ids, string Pairs, string Extract, string Before, bool Block);
}
