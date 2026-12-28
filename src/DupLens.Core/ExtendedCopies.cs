using System.Numerics;

namespace DupLens.Core;

/// <summary>A method and a longer one that contains almost all of it, in order.</summary>
/// <param name="Common">Tokens of the shorter method found in the longer one.</param>
public sealed record ExtendedPair(ExtractedUnit Shorter, ExtractedUnit Longer, int Common);

/// <summary>Methods linked by such pairs; the largest common part comes first.</summary>
public sealed record ExtendedCopy(IReadOnlyList<ExtendedPair> Pairs)
{
    public IReadOnlyList<ExtractedUnit> Members { get; } = Pairs.SelectMany(p => new[] { p.Shorter, p.Longer }).DistinctBy(m => m.Info)
        .OrderBy(m => m.Info.FilePath, StringComparer.Ordinal).ThenBy(m => m.Info.StartOffset).ToList();
}

/// <summary>Copies that similarity gates miss: one of the methods got an extra check, a wrapper or a variable. An added
/// variable shifts the numbers of all the next ones, so parameters and locals are compared without numbers here.
/// Most such pairs are boilerplate: it has few branches, repeats in many methods and calls different things. Any of these
/// excludes a pair.
/// The result affects neither families, nor their order, nor the exit code.</summary>
public static class ExtendedCopies
{
    /// <summary>Part of the shorter method the longer one has to contain.</summary>
    private const double MinCommon = 0.9;

    /// <summary>Part of the shorter method's fingerprints a candidate shares.</summary>
    private const double MinSharedFingerprints = 0.6;

    /// <summary>Smaller methods are compared only to tell how common the pattern is.</summary>
    private const int MinComparedTokens = 60;

    private const int MinTokens = 100;

    /// <summary>With more added code the methods do different things.</summary>
    private const double MinLengthRatio = 0.7;

    /// <summary>Branches, loops, handlers and combined conditions in the common part.</summary>
    private const int MinBranches = 4;

    /// <summary>Methods whose comparison would need a larger table are skipped: 2,000 tokens against 2,000.</summary>
    private const long MaxCells = 4_000_000;

    /// <summary>Similarity of what the methods call and use. Below it the text is alike, but the work is different.</summary>
    private const double MinSharedApi = 0.6;

    /// <summary>A method with more look-alikes is written after a common pattern.</summary>
    private const int MaxLookAlikes = 2;

    public static IReadOnlyList<ExtendedCopy> Find(IReadOnlyList<ExtractedUnit> units, IEnumerable<CloneFamily> families, CancellationToken ct = default)
    {
        var methods = SharedFragments.MainMethods(units.Where(u => !u.Tokens.IsDefaultOrEmpty && u.Tokens.Length >= MinComparedTokens));
        var tokens = Encode(methods);
        var options = new ParallelOptions { CancellationToken = ct, MaxDegreeOfParallelism = Math.Max(1, Environment.ProcessorCount / 2) };

        var found = new List<(int Other, int Common)>[methods.Length];
        var candidates = Candidates(methods, families, options);
        Parallel.For(0, methods.Length, options, i =>
        {
            found[i] = [];
            if (candidates[i].Count == 0) return;
            var matcher = new Matcher(tokens[i]);
            foreach (int j in candidates[i])
                if (matcher.Common(tokens[j]) is var common && common >= MinCommon * tokens[i].Length) found[i].Add((j, common));
        });

        var lookAlikes = new int[methods.Length];
        for (int i = 0; i < found.Length; i++)
            foreach (var (j, _) in found[i])
            {
                lookAlikes[i]++;
                lookAlikes[j]++;
            }
        var pairs = found.SelectMany((list, i) => list.Select(x => (Shorter: i, Longer: x.Other, x.Common)))
            .Where(p => tokens[p.Shorter].Length >= MinTokens && tokens[p.Shorter].Length >= MinLengthRatio * tokens[p.Longer].Length)
            .Where(p => lookAlikes[p.Shorter] <= MaxLookAlikes && lookAlikes[p.Longer] <= MaxLookAlikes)
            .Where(p => PairVerifier.ApiJaccard(methods[p.Shorter], methods[p.Longer]) >= MinSharedApi)
            .Where(p => CommonBranches(tokens[p.Shorter], tokens[p.Longer], [.. methods[p.Shorter].Tokens.Select(CommonFragment.IsBranch)]) >= MinBranches)
            .Select(p => new ExtendedPair(methods[p.Shorter], methods[p.Longer], p.Common)).ToList();
        return UnionFind.Connected(pairs, p => [p.Shorter.Info, p.Longer.Info])
            .Select(g => new ExtendedCopy(g.OrderByDescending(p => p.Common).ToList()))
            .OrderByDescending(g => g.Pairs[0].Common).ThenBy(g => g.Members[0].Info.FilePath, StringComparer.Ordinal)
            .ThenBy(g => g.Members[0].Info.StartOffset).ToList();
    }

    /// <summary>Token texts as numbers; parameters and locals are one text.</summary>
    private static int[][] Encode(ExtractedUnit[] methods)
    {
        var ids = new Dictionary<string, int>(StringComparer.Ordinal);
        return methods.Select(m => m.Tokens.Select(t =>
        {
            string text = Masked(t).Text;
            if (!ids.TryGetValue(text, out int id)) ids[text] = id = ids.Count;
            return id;
        }).ToArray()).ToArray();
    }

    private static NormToken Masked(NormToken t) => CommonFragment.IsSlot(t.Text) ? t with { Text = "$" } : t;

    /// <summary>For every method the longer ones that may contain it and are not in a family with it. Of equal lengths the one
    /// with more fingerprints counts as longer; when these are equal too, the thresholds are the same for both.</summary>
    internal static List<int>[] Candidates(ExtractedUnit[] methods, IEnumerable<CloneFamily> families, ParallelOptions options)
    {
        var reported = SharedFragments.ByPlace(families.Where(f => Baseline.IsLogical(f) || NearCopy.IsRaised(f)).Select(f => f.Members));
        var familiesOf = methods.Select(m => reported.GetValueOrDefault((m.Info.FilePath, m.Info.StartOffset)) ?? []).ToArray();
        var membersOf = familiesOf.SelectMany((ids, i) => ids.Select(id => (Family: id, Method: i))).GroupBy(x => x.Family, x => x.Method).ToDictionary(g => g.Key, g => g.ToArray());
        var fingerprints = new IReadOnlyCollection<ulong>[methods.Length];
        Parallel.For(0, methods.Length, options, i =>
            fingerprints[i] = Winnowing.Compute([.. methods[i].Tokens.Select(Masked)]).Select(f => f.Hash).ToHashSet());
        var sets = RankedSets.Rank(fingerprints, EqualityComparer<ulong>.Default);
        bool MayContain(int j, int i)
        {
            int length = methods[i].Tokens.Length, other = methods[j].Tokens.Length;
            return (other, sets[j].Length, j).CompareTo((length, sets[i].Length, i)) > 0 && other <= 2 * length && (long)length * other <= MaxCells
                && !PairVerifier.OverlapsInSameFile(methods[i], methods[j]);
        }
        var index = new Dictionary<int, List<int>>();
        for (int i = 0; i < sets.Length; i++)
            foreach (int h in sets[i])
                (index.TryGetValue(h, out var list) ? list : index[h] = []).Add(i);

        var candidates = new List<int>[methods.Length];
        Parallel.For(0, methods.Length, options, () => new int[methods.Length], (i, _, seenBy) =>
        {
            candidates[i] = [];
            // Pairs of a family are known. A large one would otherwise be compared with itself.
            foreach (int family in familiesOf[i])
                foreach (int j in membersOf[family]) seenBy[j] = i + 1;
            foreach (int h in RankedSets.Prefix(sets[i], MinSharedFingerprints))
                foreach (int j in index[h])
                {
                    if (seenBy[j] == i + 1) continue;
                    seenBy[j] = i + 1;
                    if (MayContain(j, i) && RankedSets.Common(sets[i], sets[j]) >= MinSharedFingerprints * sets[i].Length) candidates[i].Add(j);
                }
            candidates[i].Sort();
            return seenBy;
        }, _ => { });
        return candidates;
    }

    internal static int CommonLength(int[] a, int[] b) => new Matcher(a).Common(b);

    /// <summary>Length of the longest common subsequence with one method, 64 tokens at a time (Hyyrö).</summary>
    private sealed class Matcher
    {
        private readonly int _words;
        private readonly ulong _last;
        private readonly Dictionary<int, ulong[]> _positions = [];

        public Matcher(int[] tokens)
        {
            _words = (tokens.Length + 63) / 64;
            _last = tokens.Length % 64 == 0 ? ulong.MaxValue : (1UL << (tokens.Length % 64)) - 1;
            for (int i = 0; i < tokens.Length; i++)
                (_positions.TryGetValue(tokens[i], out var bits) ? bits : _positions[tokens[i]] = new ulong[_words])[i / 64] |= 1UL << (i % 64);
        }

        public int Common(int[] other)
        {
            var row = new ulong[_words];
            Array.Fill(row, ulong.MaxValue);
            foreach (int token in other)
            {
                if (!_positions.TryGetValue(token, out var bits)) continue;
                ulong carry = 0;
                for (int w = 0; w < row.Length; w++)
                {
                    ulong v = row[w], u = v & bits[w];
                    ulong sum = unchecked(v + u), next = sum < v ? 1UL : 0;
                    ulong total = unchecked(sum + carry);
                    if (total < sum) next = 1;
                    row[w] = total | (v & ~bits[w]);
                    carry = next;
                }
            }
            int common = 0;
            for (int w = 0; w < row.Length; w++) common += BitOperations.PopCount(~row[w] & (w == row.Length - 1 ? _last : ulong.MaxValue));
            return common;
        }
    }

    /// <summary>The most branches a longest common subsequence may have. There are often several, and the one a walk through the
    /// table would find depends on which method comes first.</summary>
    /// <param name="isBranch">For every token of the first method.</param>
    internal static int CommonBranches(int[] a, int[] b, bool[] isBranch)
    {
        // One number for both: a common token weighs more than all the branches together.
        int token = Math.Min(a.Length, b.Length) + 1;
        int[] previous = new int[b.Length + 1], row = new int[b.Length + 1];
        for (int i = 0; i < a.Length; i++)
        {
            int weight = token + (isBranch[i] ? 1 : 0);
            for (int j = 0; j < b.Length; j++)
                row[j + 1] = a[i] == b[j] ? previous[j] + weight : Math.Max(previous[j + 1], row[j]);
            (previous, row) = (row, previous);
        }
        return previous[^1] % token;
    }
}
