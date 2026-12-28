namespace DupLens.Core;

/// <summary>Sets as sorted numbers, rare elements first, for exact similarity joins. Two sets that share at least the
/// part t of A have a common element among the first |A| − t·|A| + 1 elements of A, whatever the order is, and rare
/// elements leave the fewest sets to compare.</summary>
public static class RankedSets
{
    /// <summary>Repeated elements get a separate number for each repetition, so multisets are compared as sets.</summary>
    public static int[][] Rank<T>(IReadOnlyList<IReadOnlyCollection<T>> sets, IEqualityComparer<T> comparer) where T : notnull
    {
        var ids = new Dictionary<(T, int), int>(new Repeated<T>(comparer));
        var frequency = new List<int>();
        var ranked = new int[sets.Count][];
        for (int i = 0; i < ranked.Length; i++)
        {
            var repeats = new Dictionary<T, int>(comparer);
            ranked[i] = new int[sets[i].Count];
            int k = 0;
            foreach (var element in sets[i])
            {
                int repeat = repeats[element] = repeats.GetValueOrDefault(element) + 1;
                if (!ids.TryGetValue((element, repeat), out int id))
                {
                    ids[(element, repeat)] = id = frequency.Count;
                    frequency.Add(0);
                }
                frequency[id]++;
                ranked[i][k++] = id;
            }
        }

        var rank = new int[frequency.Count];
        int next = 0;
        foreach (int id in Enumerable.Range(0, rank.Length).OrderBy(id => frequency[id]).ThenBy(id => id)) rank[id] = next++;
        foreach (int[] set in ranked)
        {
            for (int k = 0; k < set.Length; k++) set[k] = rank[set[k]];
            Array.Sort(set);
        }
        return ranked;
    }

    /// <summary>The elements to look up when the sets must share at least this part of <paramref name="set"/>.</summary>
    public static ReadOnlySpan<int> Prefix(int[] set, double part) =>
        set.AsSpan(0, Math.Clamp(set.Length - (int)Math.Ceiling(part * set.Length - 1e-9) + 1, 0, set.Length));

    /// <summary>Number of common elements.</summary>
    public static int Common(int[] a, int[] b)
    {
        int i = 0, j = 0, common = 0;
        while (i < a.Length && j < b.Length)
        {
            if (a[i] == b[j])
            {
                common++;
                i++;
                j++;
            }
            else if (a[i] < b[j]) i++;
            else j++;
        }
        return common;
    }

    public static double Jaccard(int[] a, int[] b)
    {
        if (a.Length == 0 || b.Length == 0) return 0;
        int common = Common(a, b);
        return common / (double)(a.Length + b.Length - common);
    }

    private sealed class Repeated<T>(IEqualityComparer<T> comparer) : IEqualityComparer<(T Element, int Repeat)> where T : notnull
    {
        public bool Equals((T Element, int Repeat) x, (T Element, int Repeat) y) => x.Repeat == y.Repeat && comparer.Equals(x.Element, y.Element);
        public int GetHashCode((T Element, int Repeat) x) => HashCode.Combine(comparer.GetHashCode(x.Element), x.Repeat);
    }
}
