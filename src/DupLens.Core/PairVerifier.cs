using System.Collections.Immutable;

namespace DupLens.Core;

/// <summary>T3 verification (§5.4): evidence computation, acceptance gates, fragment merging.
/// Pure POCO math — no Roslyn, no reparse.</summary>
public static class PairVerifier
{
    public static CloneEvidence ComputeEvidence(ExtractedUnit a, ExtractedUnit b, DetectionProfile? profile = null)
    {
        var p = profile ?? DetectionProfile.Default;
        double structJ = BagJaccard(a.SubtreeBag, b.SubtreeBag);

        var fpsA = FpSet(a);
        var fpsB = FpSet(b);
        int fpInter = IntersectionCount(fpsA, fpsB);
        double fpJ = Jaccard(fpInter, fpsA.Count, fpsB.Count);
        double containment = Math.Min(fpsA.Count, fpsB.Count) == 0 ? 0
            : fpInter / (double)Math.Min(fpsA.Count, fpsB.Count);

        double lcs = LcsRatio(a.Tokens, b.Tokens);
        double token = double.IsNaN(lcs) ? fpJ : 0.5 * fpJ + 0.5 * lcs;

        double api = ApiJaccard(a, b);
        double score = p.StructWeight * structJ + p.TokenWeight * token + p.ApiWeight * api;
        return new CloneEvidence(structJ, token, containment, api, score);
    }

    public static bool PassesT3Gate(CloneEvidence e, DetectionProfile? profile = null)
    {
        var p = profile ?? DetectionProfile.Default;
        return (e.Token >= p.T3TokenGate && e.Struct >= p.T3StructGate) ||
            (e.Containment >= p.SubsetContainmentGate && e.Token >= p.SubsetTokenGate);
    }

    public static double ApiJaccard(ExtractedUnit a, ExtractedUnit b)
    {
        if (a.ApiSet.IsDefaultOrEmpty || b.ApiSet.IsDefaultOrEmpty) return 0;
        var sa = new HashSet<string>(a.ApiSet, StringComparer.Ordinal);
        var sb = new HashSet<string>(b.ApiSet, StringComparer.Ordinal);
        return Jaccard(IntersectionCount(sa, sb), sa.Count, sb.Count);
    }

    /// <summary>Both methods use members or types from outside the base class library, and none in common.</summary>
    public static bool OwnApiDisjoint(ExtractedUnit a, ExtractedUnit b)
    {
        static HashSet<string> Own(ExtractedUnit u) => u.ApiSet.IsDefaultOrEmpty ? new(StringComparer.Ordinal) :
            u.ApiSet.Where(IsOwn).ToHashSet(StringComparer.Ordinal);
        // "call:string.Trim()" and "type:global::System.DateTime" are the library's; "…List<global::App.Order>" is not.
        static bool IsOwn(string id)
        {
            const string root = "global::";
            for (int at = id.IndexOf(root, StringComparison.Ordinal); at >= 0; at = id.IndexOf(root, at + 1, StringComparison.Ordinal))
                if (!id.AsSpan(at + root.Length).StartsWith("System.", StringComparison.Ordinal)) return true;
            return false;
        }
        var (sa, sb) = (Own(a), Own(b));
        return sa.Count > 0 && sb.Count > 0 && !sa.Overlaps(sb);
    }

    private static double Jaccard(int intersection, int countA, int countB) =>
        countA + countB == 0 ? 0 : intersection / (double)(countA + countB - intersection);

    /// <summary>Intersection size without the allocating Intersect() iterator — scans the smaller set.</summary>
    private static int IntersectionCount<T>(HashSet<T> a, HashSet<T> b)
    {
        var (small, large) = a.Count <= b.Count ? (a, b) : (b, a);
        int n = 0;
        foreach (var x in small)
            if (large.Contains(x)) n++;
        return n;
    }

    /// <summary>Nested units in one file (a method and its local function) are not clone candidates.</summary>
    public static bool OverlapsInSameFile(ExtractedUnit a, ExtractedUnit b) =>
        string.Equals(a.Info.FilePath, b.Info.FilePath, StringComparison.OrdinalIgnoreCase) &&
        a.Info.StartOffset < b.Info.EndOffset && b.Info.StartOffset < a.Info.EndOffset;

    /// <summary>Merge matched winnow blocks into fragments with gaps (§5.4 step 5).
    /// Occurrences of a shared fingerprint are paired in order (monotone greedy heuristic).</summary>
    public static IReadOnlyList<FragmentPair> MergeFragments(ExtractedUnit a, ExtractedUnit b)
    {
        if (a.Fps.IsDefaultOrEmpty || b.Fps.IsDefaultOrEmpty ||
            a.Tokens.IsDefaultOrEmpty || b.Tokens.IsDefaultOrEmpty)
            return [];

        var posA = PositionsByHash(a);
        var posB = PositionsByHash(b);

        var intervals = new List<(int StartA, int EndA, int StartB, int EndB)>();
        foreach (var (hash, listA) in posA)
        {
            if (!posB.TryGetValue(hash, out var listB)) continue;
            int paired = Math.Min(listA.Count, listB.Count);
            for (int i = 0; i < paired; i++)
            {
                intervals.Add((listA[i], listA[i] + Detection.WinnowK, listB[i], listB[i] + Detection.WinnowK));
                if (intervals.Count >= Detection.MaxFragmentIntervals) break;
            }
            if (intervals.Count >= Detection.MaxFragmentIntervals) break;
        }
        if (intervals.Count == 0) return [];

        intervals.Sort((x, y) => x.StartA != y.StartA ? x.StartA.CompareTo(y.StartA) : x.StartB.CompareTo(y.StartB));
        var fragments = new List<FragmentPair>();
        var cur = intervals[0];
        for (int i = 1; i < intervals.Count; i++)
        {
            var next = intervals[i];
            if (next.StartA <= cur.EndA + Detection.FragmentGapTolerance &&
                next.StartB <= cur.EndB + Detection.FragmentGapTolerance)
            {
                cur = (cur.StartA, Math.Max(cur.EndA, next.EndA), cur.StartB, Math.Max(cur.EndB, next.EndB));
            }
            else
            {
                AddFragment(fragments, a, b, cur);
                cur = next;
            }
        }
        AddFragment(fragments, a, b, cur);
        return fragments;
    }

    private static void AddFragment(
        List<FragmentPair> fragments, ExtractedUnit a, ExtractedUnit b,
        (int StartA, int EndA, int StartB, int EndB) f)
    {
        if (f.EndA - f.StartA < Detection.WinnowK || f.EndB - f.StartB < Detection.WinnowK) return;
        fragments.Add(new FragmentPair(
            a.Info.StartLine + a.Tokens[f.StartA].Line,
            a.Info.StartLine + a.Tokens[f.EndA - 1].Line,
            b.Info.StartLine + b.Tokens[f.StartB].Line,
            b.Info.StartLine + b.Tokens[f.EndB - 1].Line,
            f.EndA - f.StartA));
    }

    private static Dictionary<ulong, List<int>> PositionsByHash(ExtractedUnit u)
    {
        var map = new Dictionary<ulong, List<int>>();
        foreach (var fp in u.Fps)
        {
            if (!map.TryGetValue(fp.Hash, out var list)) map[fp.Hash] = list = [];
            list.Add(fp.Pos);
        }
        return map;
    }

    private static HashSet<ulong> FpSet(ExtractedUnit u) =>
        u.Fps.IsDefaultOrEmpty ? [] : new HashSet<ulong>(u.Fps.Select(f => f.Hash));

    /// <summary>Multiset Jaccard: Σmin / Σmax over subtree-hash counts.</summary>
    private static double BagJaccard(ImmutableArray<Hash128> a, ImmutableArray<Hash128> b)
    {
        if (a.IsDefaultOrEmpty || b.IsDefaultOrEmpty) return 0;
        var counts = new Dictionary<Hash128, int>();
        foreach (var h in a) counts[h] = counts.GetValueOrDefault(h) + 1;
        int inter = 0;
        foreach (var h in b)
        {
            if (counts.TryGetValue(h, out int c) && c > 0)
            {
                inter++;
                counts[h] = c - 1;
            }
        }
        return inter / (double)(a.Length + b.Length - inter);
    }

    /// <summary>LCS length / max length over (kind, text) — line offsets deliberately ignored.
    /// Returns NaN when the O(n·m) budget is exceeded.</summary>
    private static double LcsRatio(ImmutableArray<NormToken> a, ImmutableArray<NormToken> b)
    {
        if (a.IsDefaultOrEmpty || b.IsDefaultOrEmpty) return 0;
        if ((long)a.Length * b.Length > Detection.LcsCellBudget) return double.NaN;

        var prev = new int[b.Length + 1];
        var cur = new int[b.Length + 1];
        for (int i = 0; i < a.Length; i++)
        {
            for (int j = 0; j < b.Length; j++)
                cur[j + 1] = a[i].Kind == b[j].Kind && a[i].Text == b[j].Text
                    ? prev[j] + 1
                    : Math.Max(prev[j + 1], cur[j]);
            (prev, cur) = (cur, prev);
            Array.Clear(cur);
        }
        return prev[b.Length] / (double)Math.Max(a.Length, b.Length);
    }
}
