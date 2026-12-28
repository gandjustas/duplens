using System.Collections.Immutable;

namespace DupLens.Core;

/// <summary>Budgets of the T3 candidate search. Reaching one is reported as a scan warning.</summary>
/// <param name="MaxCandidatePairs">Only pairs that can pass the T3 gates count. 20,600 real methods gave 152,000 of them.</param>
public sealed record GroupingLimits(int MaxCandidatePairs = 2_000_000, int MaxGraphExpansions = 20_000)
{
    public static GroupingLimits Default { get; } = new();
}

/// <summary>Proposes unit pairs for T3 verification; it never decides whether a pair is a clone.</summary>
internal sealed class T3CandidateGenerator(IReadOnlyList<ExtractedUnit> units, GroupingLimits limits, ICollection<string>? warnings)
{
    private const int MaxCallersPerSymbol = 50;
    private const int BlockSize = 512;

    /// <summary>MinHash-LSH over subtree bags.</summary>
    public IEnumerable<(int A, int B)> BySubtrees() =>
        MinHashLsh.CandidatePairs(units.Select(u => MinHashLsh.Signature(DistinctBag(u.SubtreeBag))).ToList());

    /// <summary>Every pair whose fingerprints allow it to pass the T3 gates. Token similarity is the mean of fingerprint
    /// Jaccard and LCS, and LCS is at most 1, so Jaccard must reach 2·gate − 1; the subset gate limits containment.
    /// Jaccard never exceeds containment, so the smaller method shares at least the lower of the two parts.</summary>
    public IEnumerable<(int A, int B)> ByFingerprints(DetectionProfile profile)
    {
        double jaccard = 2 * profile.T3TokenGate - 1, part = Math.Min(jaccard, profile.SubsetContainmentGate);
        var sets = RankedSets.Rank(units.Select(u => (IReadOnlyCollection<ulong>)(u.Fps.IsDefaultOrEmpty ? [] :
            u.Fps.Select(f => f.Hash).ToHashSet())).ToList(), EqualityComparer<ulong>.Default);
        var index = new Dictionary<int, List<int>>();
        for (int i = 0; i < sets.Length; i++)
            foreach (int h in sets[i])
            {
                if (!index.TryGetValue(h, out var list)) index[h] = list = [];
                list.Add(i);
            }

        List<int> Similar(int i, HashSet<int> seen)
        {
            seen.Clear();
            int[] a = sets[i];
            var similar = new List<int>();
            foreach (int h in RankedSets.Prefix(a, part))
                foreach (int j in index[h])
                {
                    int[] b = sets[j];
                    // The smaller set looks for the larger one, equal ones are ordered by position.
                    if (b.Length < a.Length || (b.Length == a.Length && j <= i) || !seen.Add(j)) continue;
                    int common = RankedSets.Common(a, b);
                    if (common / (double)a.Length >= profile.SubsetContainmentGate ||
                        common / (double)(a.Length + b.Length - common) >= jaccard - 1e-9) similar.Add(j);
                }
            return similar;
        }

        var pairs = new List<(int A, int B)>();
        var options = new ParallelOptions { MaxDegreeOfParallelism = Math.Max(1, Environment.ProcessorCount / 2) };
        // Blocks keep the point where the budget runs out independent of thread timing.
        for (int start = 0; start < sets.Length; start += BlockSize)
        {
            int count = Math.Min(BlockSize, sets.Length - start), first = start;
            var found = new List<int>[count];
            Parallel.For(0, count, options, () => new HashSet<int>(), (k, _, seen) =>
            {
                found[k] = Similar(first + k, seen);
                return seen;
            }, _ => { });
            for (int k = 0; k < count; k++)
                foreach (int j in found[k]) pairs.Add(first + k < j ? (first + k, j) : (j, first + k));
            if (pairs.Count <= limits.MaxCandidatePairs || start + count == sets.Length) continue;
            warnings?.Add(Strings.Warn_PairLimit.With(limits.MaxCandidatePairs, start + count, sets.Length));
            break;
        }
        pairs.Sort();
        return pairs;
    }

    /// <summary>Callers of accepted pairs are likely clones too: clones run in packs (§6, one hop).</summary>
    public IEnumerable<(int A, int B)> ByCallers(CallGraph graph, IReadOnlyList<(int A, int B)> accepted)
    {
        int expansions = 0;
        foreach (var (a, b) in accepted)
        {
            var callersA = graph.Callers(units[a].Info.SymbolKey).Take(MaxCallersPerSymbol).ToList();
            var callersB = graph.Callers(units[b].Info.SymbolKey).Take(MaxCallersPerSymbol).ToList();
            foreach (int x in callersA)
                foreach (int y in callersB)
                {
                    if (expansions++ >= limits.MaxGraphExpansions)
                    {
                        warnings?.Add(Strings.Warn_GraphLimit.With(limits.MaxGraphExpansions));
                        yield break;
                    }
                    yield return (x, y);
                }
        }
    }

    private static HashSet<Hash128> DistinctBag(ImmutableArray<Hash128> bag) =>
        bag.IsDefaultOrEmpty ? [] : [.. bag];
}
