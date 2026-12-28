using System.Collections.Concurrent;

namespace DupLens.History;

internal sealed record Side(string File, string Method, string Name, int Line, int Tokens, int? TokensAfter, string Text, string? TextAfter);
internal sealed record Candidate(string Commit, string? Merged, string Date, string Subject, string Kind, string Target, double Similarity, Side[] Members);

internal static class Miner
{
    private const int MinTokens = 30;

    /// <summary>Pairs of similar methods that became shorter or disappeared in one commit, while both began to call
    /// the same method or a new method took over their common part. Every candidate still has to be read.</summary>
    public static List<Candidate> Merges(Repository repo, double similarity)
    {
        var commits = repo.Commits().Where(c => c.Parent.Length > 0 && c.Files.Count <= 80).ToList();
        Console.WriteLine($"Коммитов: {commits.Count}");
        var found = new ConcurrentBag<Candidate>();
        var parsed = new ConcurrentDictionary<string, MethodText[]>(StringComparer.Ordinal);
        MethodText[] Load(string blob, string file) =>
            [.. parsed.GetOrAdd(blob, id => MethodText.Parse("", repo.Blob(id))).Select(m => m with { File = file })];

        // Dedicated threads: each one keeps its own git process.
        Parallel.ForEach(commits, new ParallelOptions { MaxDegreeOfParallelism = Math.Clamp(Environment.ProcessorCount / 2, 1, 8) }, commit =>
        {
            var before = commit.Files.SelectMany(f => Load(f.Before, f.Path)).DistinctBy(m => m.Id).ToList();
            var after = commit.Files.SelectMany(f => Load(f.After, f.Path)).DistinctBy(m => m.Id).ToDictionary(m => m.Id, StringComparer.Ordinal);
            var known = before.ToDictionary(m => m.Id, StringComparer.Ordinal);
            var added = after.Values.Where(m => !known.ContainsKey(m.Id) && m.Tokens >= 12).ToList();
            var reduced = before.Where(m => m.Tokens >= MinTokens).Select(m => (Old: m, New: after.GetValueOrDefault(m.Id)))
                .Where(x => x.New is null || x.Old.Tokens - x.New.Tokens >= 12 && x.New.Tokens < x.Old.Tokens * 0.8).ToList();
            if (reduced.Count > 300) return; // a mass rewrite, not a merge

            void Add(string kind, string target, double score, (MethodText Old, MethodText? New) a, (MethodText Old, MethodText? New) b) =>
                found.Add(new Candidate(commit.Parent, commit.Sha, commit.Date, commit.Subject, kind, target, Math.Round(score, 3), [Describe(a), Describe(b)]));

            for (int i = 0; i < reduced.Count; i++)
            {
                var a = reduced[i];
                for (int j = i + 1; j < reduced.Count; j++)
                {
                    var b = reduced[j];
                    double score = MethodText.Similarity(a.Old, b.Old);
                    if (score < similarity) continue;
                    var common = a.New is null || b.New is null ? []
                        : a.New.Calls.Except(a.Old.Calls).Intersect(b.New.Calls.Except(b.Old.Calls)).ToList();
                    var targets = added.Where(m => m.SharedBy(a.Old, b.Old) >= 0.5).ToList();
                    if (common.Count > 0) Add("call", string.Join(", ", common), score, a, b);
                    // Two targets mean that both methods were moved or renamed, not merged.
                    else if (targets.Count == 1) Add("move", targets[0].Id, score, a, b);
                }
                if (a.New is null) continue;
                foreach (var b in after.Values.Where(m => m.Id != a.Old.Id && m.Tokens >= 20 && a.New.Calls.Contains(m.Name) && !a.Old.Calls.Contains(m.Name)))
                    if (known.TryGetValue(b.Id, out var old) && MethodText.Similarity(a.Old, old) is var score && score >= similarity)
                        Add("reuse", b.Id, score, a, (old, b));
            }
        });
        return [.. found.OrderByDescending(c => c.Date, StringComparer.Ordinal).ThenBy(c => c.Merged, StringComparer.Ordinal)
            .ThenByDescending(c => c.Similarity).ThenBy(c => c.Members[0].Method, StringComparer.Ordinal).ThenBy(c => c.Members[1].Method, StringComparer.Ordinal)];
    }

    /// <summary>Random pairs of one tree, the same number from every band of similarity. A file is used once.</summary>
    public static List<Candidate> Sample(Repository repo, string commit, int perBand, int seed, ISet<string> usedFiles)
    {
        double[] bands = [0.35, 0.45, 0.6, 0.8, 1.01];
        var methods = repo.Files(commit, Workspace.IsSource).AsParallel().AsOrdered()
            .SelectMany(f => MethodText.Parse(f.Path, repo.Blob(f.Blob))).Where(m => m.Tokens >= MinTokens).ToList();
        Console.WriteLine($"Методов: {methods.Count}");
        var pairs = Enumerable.Range(0, methods.Count).AsParallel().AsOrdered().SelectMany(i =>
        {
            var near = new List<(MethodText A, MethodText B, double Score)>();
            for (int j = i + 1; j < methods.Count; j++)
            {
                var (a, b) = (methods[i], methods[j]);
                int small = Math.Min(a.Trigrams.Count, b.Trigrams.Count), large = Math.Max(a.Trigrams.Count, b.Trigrams.Count);
                if (small >= bands[0] * large && MethodText.Similarity(a, b) is var score && score >= bands[0]) near.Add((a, b, score));
            }
            return near;
        }).ToList();
        Console.WriteLine($"Похожих пар: {pairs.Count}");
        var random = new Random(seed);
        var order = pairs.OrderBy(p => p.A.Id, StringComparer.Ordinal).ThenBy(p => p.B.Id, StringComparer.Ordinal).ToArray();
        random.Shuffle(order);
        var names = new HashSet<string>(StringComparer.Ordinal);
        var chosen = new List<Candidate>();
        for (int band = 0; band + 1 < bands.Length; band++)
        {
            int left = perBand;
            foreach (var (a, b, score) in order.Where(p => p.Score >= bands[band] && p.Score < bands[band + 1]))
            {
                if (left == 0) break;
                // One pair for each combination of names, otherwise startup classes and constructors would fill the sample.
                if (usedFiles.Contains(a.File) || usedFiles.Contains(b.File) || !names.Add(string.CompareOrdinal(a.Name, b.Name) < 0 ? a.Name + b.Name : b.Name + a.Name)) continue;
                usedFiles.Add(a.File);
                usedFiles.Add(b.File);
                chosen.Add(new Candidate(commit, null, "", "", "sample", "", Math.Round(score, 3), [Describe((a, null)), Describe((b, null))]));
                left--;
            }
        }
        return chosen;
    }

    private static Side Describe((MethodText Old, MethodText? New) m) =>
        new(m.Old.File, m.Old.Key, m.Old.Name, m.Old.Line, m.Old.Tokens, m.New?.Tokens, m.Old.Text, m.New?.Text);
}
