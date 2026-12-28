using System.Diagnostics;
using System.Text;
using System.Text.Json;
using DupLens.Core;
using DupLens.Ranking;
using DupLens.Roslyn;
using DupLens.Storage;

// Usage: Ranking <labels.json> <indexes dir> [--split development] [--repos <dir>] [--top <solution>]
Console.OutputEncoding = Encoding.UTF8;
string Option(string name, string fallback)
{
    int i = Array.IndexOf(args, name);
    return i >= 0 && i + 1 < args.Length ? args[i + 1] : fallback;
}
if (args.Length < 2)
{
    Console.Error.WriteLine("Ranking <labels.json> <indexes dir> [--split development|control|all] [--repos <dir>] [--top <solution>]");
    return 3;
}

string split = Option("--split", "development"), repos = Option("--repos", ""), top = Option("--top", "");
var labels = JsonSerializer.Deserialize<Label[]>(File.ReadAllText(args[0]), JsonSerializerOptions.Web)!
    .Where(l => split == "all" || l.Split == split).ToLookup(l => l.Repo, StringComparer.Ordinal);

// Candidate orders. The verdict stays the first key: a report lists Extract before Inspect.
// One place in the list is a topic, except in the "separate" order, where every finding takes its own place.
var variants = new (string Name, Func<CloneFamily, int, double> Key)[]
{
    ("current", (f, _) => f.Priority),
    ("separate", (f, _) => f.Priority),
    ("advice", (f, _) => f.Priority * Advice(f)),
    ("size", (f, _) => Size(f)),
    ("churn", (f, churn) => f.Priority * Churn(churn)),
    ("churn+advice", (f, churn) => f.Priority * Churn(churn) * Advice(f)),
    ("churn only", (_, churn) => churn),
    ("flat", (f, _) => Flat(f, f.Priority)),
    ("no fan-in", (f, _) => f.Priority / Math.Log2(2 + Math.Min(f.FanIn, 16))),
};

var solutions = await Task.WhenAll(labels.Select(g => Task.Run(() => Load(g.Key, g.ToList()))));
Console.WriteLine($"Split: {split}, {labels.Sum(g => g.Count())} labelled pairs, {solutions.Length} solutions");
foreach (var s in solutions)
    Console.WriteLine($"  {s.Name}: {s.Families.Count} findings, {s.Judged.Count} judged, {s.Strong} strong pairs in {s.Judged.Values.Count(g => g == 2)} findings, {s.MissedStrong} not found, files with changes {s.Changes}");

foreach (int k in new[] { 10, 50 })
{
    var shownFirst = solutions.Select(s => (s.Judged, Findings: Topics.Group(s.Families).Take(k).SelectMany(t => t).ToList())).ToList();
    Console.WriteLine($"First {k} places of every solution: {shownFirst.Sum(s => s.Findings.Count)} findings, {shownFirst.Sum(s => s.Findings.Count(s.Judged.ContainsKey))} judged");
}

Console.WriteLine();
Console.WriteLine($"{"order",-18} {"nDCG",6} {"P@10",6} {"P@50",6} {"2@10",6} {"2@50",6} {"strong in top 10",17} {"strong in top 50",17}");
foreach (var (name, key) in variants)
{
    var rows = solutions.Select(s =>
    {
        // A topic stands where its best finding would.
        var places = s.Families.GroupBy(f => name == "separate" ? f : (object?)f.Topic ?? f)
            .Select(g => g.OrderBy(f => name == "flat" ? 0 : (int)f.Review).ThenByDescending(f => key(f, s.Churn[f])).ToList())
            .OrderBy(t => name == "flat" ? 0 : (int)t[0].Review).ThenByDescending(t => key(t[0], s.Churn[t[0]])).ToList();
        var judged = places.Select(t => t.Max(f => s.Judged.GetValueOrDefault(f, -1))).Where(g => g >= 0).ToList();
        var strong = places.SelectMany((t, i) => t.Where(f => s.Judged.GetValueOrDefault(f, -1) == 2).Select(_ => i)).ToList();
        return (Ndcg: Ndcg(judged), Judged: judged, Strong: strong);
    }).ToList();
    double Mean(Func<IReadOnlyList<int>, double> metric) => rows.Where(r => r.Judged.Count > 0).Average(r => metric(r.Judged));
    Console.WriteLine($"{name,-18} {rows.Where(r => !double.IsNaN(r.Ndcg)).Average(r => r.Ndcg),6:F3} " +
        $"{Mean(j => Share(j, 10, 1)),6:P0} {Mean(j => Share(j, 50, 1)),6:P0} {Mean(j => Share(j, 10, 2)),6:P0} {Mean(j => Share(j, 50, 2)),6:P0} " +
        $"{rows.Sum(r => r.Strong.Count(i => i < 10)),17} {rows.Sum(r => r.Strong.Count(i => i < 50)),17}");
}

var extract = solutions.SelectMany(s => s.Judged).Where(x => x.Key.Review == ReviewLevel.Extract).GroupBy(x => x.Value).ToDictionary(g => g.Key, g => g.Count());
int total = extract.Values.Sum();
Console.WriteLine();
Console.WriteLine($"Extract: {total} judged, {extract.GetValueOrDefault(2)} deserve it, {extract.GetValueOrDefault(1)} need a review, {extract.GetValueOrDefault(0)} should stay separate" +
    (total > 0 ? $", too categorical {(total - extract.GetValueOrDefault(2)) / (double)total:P0}" : ""));

if (solutions.FirstOrDefault(s => s.Name == top) is { } shown)
    foreach (var (f, i) in shown.Families.Take(50).Select((f, i) => (f, i + 1)))
        Console.WriteLine($"{i,3} {f.Priority,6} {f.Review,-13} {f.Kind,-13} {f.Advice!.Action,-15} churn {shown.Churn[f],3} grade {(shown.Judged.TryGetValue(f, out int g) ? g : "–")} " +
            string.Join(" | ", f.Members.Take(2).Select(m => $"{m.Info.Name} {m.Info.TokenCount}t {Path.GetFileName(m.Info.FilePath)}:{m.Info.StartLine}")));
return 0;

Solution Load(string name, List<Label> pairs)
{
    // The index is migrated on open, so work on a copy.
    string copy = Path.Combine(Path.GetTempPath(), $"duplens-ranking-{Guid.NewGuid():N}.db");
    try
    {
        File.Copy(Path.Combine(args[1], name, "index.db"), copy);
        UnitBatch batch;
        using (var index = new SqliteUnitCache(copy))
            batch = index.TryLoad(index.GetMeta("fingerprint") ?? "", ShapeNormalizer.Version) ?? throw new InvalidDataException($"Stale index of {name}");
        var families = Recommendations.Rank(DuplicateGrouper.MergeDivergent(
            DuplicateGrouper.Group(batch.Units, TestsMode.Include, DetectionProfile.Default, batch.ProjectReferences, batch.LinkedSources)));

        var logical = families.Where(Baseline.IsLogical).ToList();
        var byMember = logical.SelectMany(f => f.Members.Select(m => (Id: MemberId.Of(m), f))).ToLookup(x => x.Id, x => x.f, StringComparer.Ordinal);
        var judged = new Dictionary<CloneFamily, int>(ReferenceEqualityComparer.Instance);
        int missed = 0;
        foreach (var pair in pairs)
        {
            var ids = pair.Members.Select(m => MemberId.Of(m.Project, m.Symbol)).ToList();
            var family = byMember[ids[0]].Intersect(byMember[ids[1]], ReferenceEqualityComparer.Instance).Cast<CloneFamily>().FirstOrDefault();
            if (family is null) missed += pair.Grade == 2 ? 1 : 0;
            else judged[family] = Math.Max(judged.GetValueOrDefault(family), pair.Grade);
        }

        var changes = repos.Length > 0 ? Changes(Path.Combine(repos, name)) : [];
        var churn = new Dictionary<CloneFamily, int>(ReferenceEqualityComparer.Instance);
        foreach (var f in families)
            churn[f] = f.CoreMembers.Select(m => Path.GetFullPath(m.Info.FilePath)).Distinct(StringComparer.OrdinalIgnoreCase).Sum(p => changes.GetValueOrDefault(p));
        return new Solution(name, families, judged, churn, pairs.Count(p => p.Grade == 2), missed, changes.Count);
    }
    finally
    {
        foreach (string file in new[] { copy, copy + "-wal", copy + "-shm" })
            try { File.Delete(file); } catch (IOException) { /* a leftover copy in the temp directory is harmless */ }
    }
}

// Commits of the last year per file.
static Dictionary<string, int> Changes(string repo)
{
    var counts = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
    var start = new ProcessStartInfo("git") { WorkingDirectory = repo, UseShellExecute = false, RedirectStandardOutput = true, StandardOutputEncoding = Encoding.UTF8 };
    foreach (string a in new[] { "-c", "core.quotepath=false", "log", "--since=12.months", "--no-merges", "--no-renames", "--name-only", "--format=", "--", "*.cs" })
        start.ArgumentList.Add(a);
    using var git = Process.Start(start)!;
    while (git.StandardOutput.ReadLine() is { } line)
        if (line.Length > 0)
        {
            string path = Path.GetFullPath(Path.Combine(repo, line));
            counts[path] = counts.GetValueOrDefault(path) + 1;
        }
    git.WaitForExit();
    return counts;
}

static double Advice(CloneFamily f) => f.Advice!.Action == RefactoringAction.KeepSeparate ? 0.5 : 1;
// Lifts a finding over the verdict: only informational ones stay below.
static double Flat(CloneFamily f, double key) => f.Review == ReviewLevel.Informational ? key : 1e6 + key;
static double Churn(int changes) => Math.Log2(2 + Math.Min(changes, 16));
static double Size(CloneFamily f) => f.Cost is { } c ? c.SharedTokens * (f.CoreMembers.Count - 1) : 0;
static double Share(IReadOnlyList<int> judged, int k, int grade) => judged.Take(k).Count(g => g >= grade) / (double)Math.Min(k, judged.Count);

static double Ndcg(IReadOnlyList<int> judged)
{
    static double Dcg(IEnumerable<int> grades) => grades.Select((g, i) => (Math.Pow(2, g) - 1) / Math.Log2(i + 2)).Sum();
    double ideal = Dcg(judged.OrderDescending());
    return ideal == 0 ? double.NaN : Dcg(judged) / ideal;
}

namespace DupLens.Ranking
{
    internal sealed record Label(string Repo, int Grade, string Split, Member[] Members);
    internal sealed record Member(string Project, string Symbol);
    internal sealed record Solution(string Name, IReadOnlyList<CloneFamily> Families, Dictionary<CloneFamily, int> Judged,
        Dictionary<CloneFamily, int> Churn, int Strong, int MissedStrong, int Changes);
}
