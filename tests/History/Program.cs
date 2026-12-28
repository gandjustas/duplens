using System.Collections.Concurrent;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;
using DupLens.Core;
using DupLens.Embeddings;
using DupLens.History;
using DupLens.Roslyn;
using DupLens.Storage;

Console.OutputEncoding = System.Text.Encoding.UTF8;
var json = new JsonSerializerOptions(JsonSerializerDefaults.Web)
{
    WriteIndented = true, Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull, Converters = { new JsonStringEnumConverter() },
};
void Save<T>(string path, T value) => File.WriteAllText(path, JsonSerializer.Serialize(value, json).ReplaceLineEndings("\n") + "\n");
Label[] Labels(string path) => JsonSerializer.Deserialize<Label[]>(File.ReadAllText(path), json)!;

const string work = "artifacts/history";

switch (args)
{
    case ["mine", var clone, var output]:
    {
        using var repo = new Repository(clone);
        var found = Miner.Merges(repo, 0.35);
        Save(output, found);
        Console.WriteLine($"Пар: {found.Count}, коммитов с ними: {found.Select(f => f.Merged).Distinct().Count()}");
        return 0;
    }
    case ["sample", var clone, var commit, var used, var perBand, var output]:
    {
        using var repo = new Repository(clone);
        var files = Labels(used).SelectMany(l => l.Members).Select(m => m.File).ToHashSet(StringComparer.OrdinalIgnoreCase);
        Save(output, Miner.Sample(repo, commit, int.Parse(perBand, System.Globalization.CultureInfo.InvariantCulture), seed: 20251225, files));
        return 0;
    }
    case ["check", var labels, .. var rest] when rest.Any(r => r != "--bind"):
        return await CheckAsync(labels, [.. rest.Where(r => r != "--bind")], rest.Contains("--bind"));
    case ["places", var labels, .. var rest] when rest.Any(r => r != "--bind"):
        return await PlacesAsync(labels, [.. rest.Where(r => r != "--bind")], rest.Contains("--bind"));
    default:
        Console.Error.WriteLine("mine <клон> <вывод> | sample <клон> <коммит> <разметка> <пар в диапазоне> <вывод> | check|places <разметка> <папка с клонами>... [--bind]");
        return 1;
}

async Task<(Label[] Labels, Dictionary<string, (Repository Repo, List<(string Name, string Version)> Packages)> Repositories)> OpenAsync(string labelsPath, string[] folders)
{
    var labels = Labels(labelsPath);
    if (labels.DistinctBy(l => l.Id).Count() != labels.Length || labels.Any(l => l.Members.Length != 2 || l.Grade is < 0 or > 2 || l.Reason.Length == 0))
        throw new InvalidDataException("Ошибка в разметке");
    Directory.CreateDirectory(work);
    var clones = labels.Select(l => l.Repo).Distinct().ToDictionary(r => r, r => folders.Select(f => Path.Combine(f, r)).FirstOrDefault(Directory.Exists)
        ?? throw new DirectoryNotFoundException($"Нет клона {r} в {string.Join(", ", folders)}"), StringComparer.Ordinal);
    var repositories = new Dictionary<string, (Repository Repo, List<(string Name, string Version)> Packages)>(StringComparer.Ordinal);
    foreach (var (name, path) in clones)
    {
        var repo = new Repository(path);
        repositories[name] = (repo, await Packages.LoadAsync(repo, name, Path.GetFullPath(work), CancellationToken.None));
    }
    return (labels, repositories);
}

// A method below the size limits has no unit. DupLens does not report it, so the pair counts as not found.
ExtractedUnit?[] UnitsOf(ref Label label, UnitBatch batch, bool bind)
{
    var units = label.Members.Select(m => batch.Units.SingleOrDefault(u => u.Info.FilePath == m.File && u.Info.StartLine == m.Line)).ToArray();
    if (bind)
        label = label with
        {
            Members = [.. label.Members.Zip(units, (m, u) => u is null ? m : m with { Project = u.Info.ProjectName, Symbol = u.Info.SymbolKey, RawHash = u.RawTokenHash.ToHex() })],
        };
    foreach (var (m, u) in label.Members.Zip(units))
        if (u is not null && m.RawHash != u.RawTokenHash.ToHex()) throw new InvalidDataException($"{label.Id}: код не совпадает с разметкой, {m.File}:{m.Line}");
    return units;
}

// Sections of the report depend on the other methods of the solution, so here every commit is scanned whole.
async Task<int> PlacesAsync(string labelsPath, string[] folders, bool bind)
{
    var (labels, repositories) = await OpenAsync(labelsPath, folders);
    var rows = new object?[labels.Length];
    await Parallel.ForEachAsync(labels.Index().GroupBy(l => l.Item.Commit, StringComparer.Ordinal), new ParallelOptions { MaxDegreeOfParallelism = 2 }, async (group, ct) =>
    {
        string name = group.First().Item.Repo;
        var (repo, packages) = repositories[name];
        string root = Path.GetFullPath(Path.Combine(work, "whole"));
        var batch = await WholeAsync(repo, name, group.Key, packages, root, ct);
        var result = await new Scanner(new Loaded(batch)).RunAsync(new ScanOptions(root), ct);
        foreach (int i in group.Select(l => l.Index))
        {
            var units = UnitsOf(ref labels[i], batch, bind);
            var (kind, review) = Shown.Find(result, labels[i], units);
            rows[i] = new { profile = "default", labels[i].Id, labels[i].Split, labels[i].Members, detected = kind is not null && review is not null, measured = units.All(u => u is not null), bestKind = kind, review };
        }
        Console.WriteLine($"{name} {group.Key[..10]}: методов {result.UnitsAnalyzed}, копий с дополнительным кодом {result.ExtendedCopies!.Count}, фрагментов {result.Fragments!.Listed.Count}");
    });
    foreach (var (repo, _) in repositories.Values) repo.Dispose();
    if (bind) Save(labelsPath, labels);
    Save(Path.Combine(work, "places-results.json"), new { modelId = "", normalizer = ShapeNormalizer.Version, rows });
    Console.WriteLine($"Мест: {labels.Length}, результат: {work}/places-results.json");
    return 0;
}

// Reading a whole commit takes minutes and does not depend on the search rules, so its methods are kept as an ordinary scan keeps them.
async Task<UnitBatch> WholeAsync(Repository repo, string name, string commit, List<(string Name, string Version)> packages, string root, CancellationToken ct)
{
    Directory.CreateDirectory(root);
    using var cache = new SqliteUnitCache(Path.Combine(root, commit[..10] + ".db"));
    string key = string.Join('\n', [commit, .. packages.Select(p => p.Name + " " + p.Version)]);
    if (cache.TryLoad(key, ShapeNormalizer.Version) is { } saved) return saved;
    var batch = await Workspace.LoadAsync(repo, commit, name, packages, Workspace.ProjectFiles(repo, commit), root, ct);
    // A repository may have projects whose names differ only by case; names of projects are not case-sensitive in a scan.
    var references = batch.ProjectReferences!.DistinctBy(r => r.Key, StringComparer.OrdinalIgnoreCase).ToDictionary(r => r.Key, r => r.Value, StringComparer.OrdinalIgnoreCase);
    cache.Save(key, batch with { ProjectReferences = references, SourceFiles = null, LoadInputs = null }, ShapeNormalizer.Version);
    return cache.TryLoad(key, ShapeNormalizer.Version) ?? throw new InvalidDataException("Кэш не читается: " + root);
}

async Task<int> CheckAsync(string labelsPath, string[] folders, bool bind)
{
    var (labels, repositories) = await OpenAsync(labelsPath, folders);
    var batches = new ConcurrentDictionary<string, UnitBatch>(StringComparer.Ordinal);
    await Parallel.ForEachAsync(labels.GroupBy(l => l.Commit, StringComparer.Ordinal), new ParallelOptions { MaxDegreeOfParallelism = 4 }, async (group, ct) =>
    {
        var (repo, packages) = repositories[group.First().Repo];
        batches[group.Key] = await Workspace.LoadAsync(repo, group.Key, group.First().Repo, packages,
            group.SelectMany(l => l.Members).Select(m => m.File).ToHashSet(StringComparer.Ordinal), Path.GetFullPath(work), ct);
    });
    foreach (var (repo, _) in repositories.Values) repo.Dispose();

    var options = new ScanOptions("", Tests: TestsMode.Include, Semantic: true, EmbedScope: EmbedScope.All);
    using var model = new OllamaEmbedder(options.OllamaUrl, options.Model, options.Dims);
    using var cache = new VectorCache(Path.Combine(work, "vectors.db"));
    var stage = new SemanticStage(model, cache);
    var rows = new List<object>();
    for (int i = 0; i < labels.Length; i++)
    {
        var batch = batches[labels[i].Commit];
        var units = UnitsOf(ref labels[i], batch, bind);
        foreach (string profile in new[] { "strict", "default", "lenient" })
        {
            CloneFamily? best = null;
            CloneEvidence? evidence = null;
            string difference = "";
            bool detected = false;
            if (units is [{ } a, { } b])
            {
                var opts = options with { Profile = DetectionProfile.ByName(profile) };
                var pair = batch with { Units = [a, b] };
                var result = await stage.AnalyzeAsync(pair, DuplicateGrouper.Group(pair.Units, opts.Tests, opts.Profile, pair.ProjectReferences, null), opts, CancellationToken.None);
                if (result.Status != SemanticStatus.Completed) throw new InvalidDataException($"{labels[i].Id}: {result.Warning}");
                var ranked = Recommendations.Rank(DuplicateGrouper.MergeDivergent(result.Families));
                best = ranked.FirstOrDefault(Baseline.IsLogical);
                detected = best is not null;
                evidence = PairVerifier.ComputeEvidence(a, b, opts.Profile!);
                BehaviorDiff.Classify(a.Behavior, b.Behavior, out difference);
                best ??= ranked.Count > 0 ? ranked[0] : null;
            }
            rows.Add(new
            {
                profile, labels[i].Id, labels[i].Split, labels[i].Members, detected, measured = units.All(u => u is not null),
                bestKind = best?.Kind, best?.Review, action = best?.Advice?.Action, evidence, difference,
                cos = best?.Evidence?.Cos, sharedTokens = best?.Cost?.SharedTokens, reason = best?.Advice?.Reason,
            });
        }
    }
    if (bind) Save(labelsPath, labels);
    Save(Path.Combine(work, "results.json"), new { model.ModelId, normalizer = ShapeNormalizer.Version, rows });
    Console.WriteLine($"Пар: {labels.Length}, коммитов: {batches.Count}, результат: {work}/results.json");
    return 0;
}

namespace DupLens.History
{
    /// <summary>The same format as the corpus of tests/Releases, plus the commit the code is read from.</summary>
    internal sealed record Label(string Id, string Repo, string Commit, string? Merged, int Grade, string Split, string Reason, Member[] Members);
    /// <param name="From">The first line of the common step, for shared fragments only.</param>
    internal sealed record Member(string File, int Line, string Name, string Project = "", string Symbol = "", string RawHash = "", int? From = null, int? To = null);

    internal sealed class Loaded(UnitBatch batch) : IUnitSource
    {
        public Task<UnitBatch> ExtractAsync(ScanOptions options, CancellationToken ct) => Task.FromResult(batch);
    }

    internal static class Shown
    {
        /// <summary>Where the report shows the place. Families come first, as in the report itself; without a review it is only counted.</summary>
        public static (string? Kind, string? Review) Find(ScanResult result, Label label, ExtractedUnit?[] units)
        {
            if (units is not [{ } a, { } b]) return default;
            var families = result.Families.Where(f => f.Members.Any(m => Same(m, a)) && f.Members.Any(m => Same(m, b))).ToList();
            if ((families.Find(Baseline.IsLogical) ?? families.Find(NearCopy.IsRaised)) is { } family) return (family.Kind.ToString(), family.Review.ToString());
            if (result.ExtendedCopies!.Any(c => c.Pairs.Any(p => (Same(p.Shorter, a) && Same(p.Longer, b)) || (Same(p.Shorter, b) && Same(p.Longer, a))))) return ("ExtendedCopy", "Section");
            bool Listed(SharedFragment f, ExtractedUnit u, Member m) => f.Places.Any(p => Same(p.Unit, u) && (m.From is null || (p.StartLine <= m.To && m.From <= p.EndLine)));
            if (result.Fragments!.Listed.Any(f => Listed(f, a, label.Members[0]) && Listed(f, b, label.Members[1]))) return ("SharedFragment", "Section");
            return (families.FirstOrDefault()?.Kind.ToString(), null);
        }

        private static bool Same(ExtractedUnit x, ExtractedUnit y) => x.Info.FilePath == y.Info.FilePath && x.Info.StartOffset == y.Info.StartOffset;
    }
}
