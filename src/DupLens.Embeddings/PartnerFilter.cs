using System.Collections.Immutable;
using DupLens.Core;

namespace DupLens.Embeddings;

/// <summary>Finds methods that T4 can pair with anything at all. Cosine is only one of its gates; the others need
/// no vector, and most methods have no partner that passes them. Asking the model about those methods is wasted
/// time: it takes about a hundred times longer than this check. The result never misses a pair T4 would report.</summary>
public static class PartnerFilter
{
    /// <summary>For every method, whether some other one passes the T4 gates other than cosine.</summary>
    public static bool[] Find(IReadOnlyList<ExtractedUnit> units, DetectionProfile profile, CancellationToken ct)
    {
        var found = new bool[units.Count];
        if (Math.Min(profile.T4StructGate, profile.T4ApiGate) <= 0)
        {
            Array.Fill(found, true); // such gates let every pair through
            return found;
        }

        foreach (var same in Enumerable.Range(0, units.Count).Where(i => units[i].WalkSig != default).GroupBy(i => units[i].WalkSig))
        {
            var members = same.ToList();
            if (members.Count > 1) members.ForEach(i => found[i] = true);
        }

        var bags = Rank(units, u => u.SubtreeBag, EqualityComparer<Hash128>.Default);
        var apis = Rank(units, u => u.ApiSet, StringComparer.Ordinal);
        bool Passes(int i, int j)
        {
            // The same order of operations as in PairVerifier, so that values on a gate are judged equally.
            double structure = RankedSets.Jaccard(bags[i], bags[j]);
            if (structure < profile.T4MinStruct) return false;
            double api = RankedSets.Jaccard(apis[i], apis[j]);
            if (api == 0 && apis[i].Length > 0 && apis[j].Length > 0) return false;
            return (structure >= profile.T4StructGate || api >= profile.T4ApiGate) && !PairVerifier.OverlapsInSameFile(units[i], units[j]);
        }

        Join(bags, profile.T4StructGate, found, Passes, ct);
        Join(apis, profile.T4ApiGate, found, Passes, ct);
        return found;
    }

    /// <summary>Checks the pairs whose similarity may reach the gate: sets with Jaccard ≥ t share the part t of each.</summary>
    private static void Join(int[][] sets, double gate, bool[] found, Func<int, int, bool> passes, CancellationToken ct)
    {
        var index = new Dictionary<int, List<int>>();
        for (int i = 0; i < sets.Length; i++)
            foreach (int element in RankedSets.Prefix(sets[i], gate))
            {
                if (!index.TryGetValue(element, out var list)) index[element] = list = [];
                list.Add(i);
            }

        var options = new ParallelOptions { MaxDegreeOfParallelism = Math.Max(1, Environment.ProcessorCount / 2), CancellationToken = ct };
        Parallel.For(0, sets.Length, options, () => new HashSet<int>(), (i, _, seen) =>
        {
            seen.Clear();
            foreach (int element in RankedSets.Prefix(sets[i], gate))
                foreach (int j in index[element])
                {
                    if (j >= i) break; // every pair is checked once, from its second method
                    if (Volatile.Read(ref found[i]) && Volatile.Read(ref found[j])) continue;
                    if (Math.Min(sets[i].Length, sets[j].Length) / (double)Math.Max(sets[i].Length, sets[j].Length) < gate) continue;
                    if (!seen.Add(j) || !passes(i, j)) continue;
                    Volatile.Write(ref found[i], true);
                    Volatile.Write(ref found[j], true);
                }
            return seen;
        }, _ => { });
    }

    private static int[][] Rank<T>(IReadOnlyList<ExtractedUnit> units, Func<ExtractedUnit, ImmutableArray<T>> read, IEqualityComparer<T> comparer) where T : notnull =>
        RankedSets.Rank(units.Select(u => read(u) is { IsDefaultOrEmpty: false } elements ? (IReadOnlyCollection<T>)elements : []).ToList(), comparer);
}
