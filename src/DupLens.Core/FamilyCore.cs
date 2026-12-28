namespace DupLens.Core;

/// <summary>Family core = the largest pairwise-confirmed subset (P0, review-38a44d6).
/// Exact/parametric hash classes are equivalence classes, so the largest class is a clique.
/// Otherwise the core is the maximum clique of confirmed edges containing the strongest edge
/// (exact search for small families, deterministic greedy above 16 members). Members outside
/// the core are satellites: listed in the family, but excluded from its verdict and priority.</summary>
public static class FamilyCore
{
    public sealed record Edge(int A, int B, double Score);

    private const int ExactSearchLimit = 16;

    /// <summary>Methods with the same body up to names and literal values, two or more in a set, the largest set first.</summary>
    internal static IEnumerable<List<T>> CopySets<T>(IEnumerable<T> members, Func<T, ExtractedUnit> unit) =>
        members.GroupBy(m => (unit(m).ShapeHashP, unit(m).ContentSig)).Select(g => g.ToList())
            .Where(g => g.Count >= 2)
            .OrderByDescending(g => g.Count)
            .ThenByDescending(g => g.Sum(m => unit(m).Info.TokenCount));

    public static List<int> Compute(IReadOnlyList<int> members, IReadOnlyList<ExtractedUnit> units, IReadOnlyList<Edge> edges)
    {
        if (CopySets(members.OrderBy(i => i), i => units[i]).FirstOrDefault() is { } largest) return largest;

        var memberSet = members.ToHashSet();
        var local = edges.Where(e => memberSet.Contains(e.A) && memberSet.Contains(e.B)).ToList();
        if (local.Count == 0) return members.OrderBy(i => i).Take(2).ToList();

        var adj = new Dictionary<int, HashSet<int>>();
        foreach (int i in members) adj[i] = [];
        foreach (var e in local)
        {
            adj[e.A].Add(e.B);
            adj[e.B].Add(e.A);
        }

        var seed = local.OrderByDescending(e => e.Score).ThenBy(e => e.A).ThenBy(e => e.B).First();
        var candidates = adj[seed.A].Intersect(adj[seed.B]).OrderBy(i => i).ToList();
        var best = new List<int> { seed.A, seed.B };

        if (members.Count <= ExactSearchLimit)
        {
            void Expand(List<int> cand, List<int> current)
            {
                if (current.Count > best.Count) best = [.. current];
                if (current.Count + cand.Count <= best.Count) return;
                for (int k = 0; k < cand.Count; k++)
                {
                    int v = cand[k];
                    var next = cand.Skip(k + 1).Where(w => adj[v].Contains(w)).ToList();
                    Expand(next, [.. current, v]);
                }
            }
            Expand(candidates, [seed.A, seed.B]);
        }
        else
        {
            foreach (int v in candidates)
                if (best.All(c => adj[v].Contains(c)))
                    best.Add(v);
        }
        return best.OrderBy(i => i).ToList();
    }
}
