namespace DupLens.Core;

/// <summary>Breaks chains: A resembles B and B resembles C, while A and C have little in common. Parts are merged,
/// the best connected first, while at least half of the pairs between them are clones.</summary>
internal static class FamilySplitter
{
    private const double MinLinked = 0.5;
    private const int MaxMembers = 512;

    /// <param name="members">One connected component. Components above the size limit are returned whole.</param>
    /// <param name="score">Similarity of a clone pair, zero for any other pair.</param>
    public static List<List<int>> Split(List<int> members, IReadOnlyList<ExtractedUnit> units, Func<int, int, double> score)
    {
        // Exact copies are never separated.
        var parts = members.GroupBy(i => (units[i].ShapeHashP, units[i].ContentSig)).Select(g => g.ToList()).ToList();
        if (members.Count is < 3 or > MaxMembers || parts.Count < 2) return [members];
        int n = parts.Count;
        var linked = new int[n, n];
        var best = new double[n, n];
        for (int x = 0; x < n; x++)
            for (int y = x + 1; y < n; y++)
            {
                foreach (int a in parts[x])
                    foreach (int b in parts[y])
                    {
                        double similarity = score(a, b);
                        if (similarity <= 0) continue;
                        linked[x, y]++;
                        best[x, y] = Math.Max(best[x, y], similarity);
                    }
                (linked[y, x], best[y, x]) = (linked[x, y], best[x, y]);
            }
        double[,] shared = SharedNeighbours(parts, linked);

        var live = Enumerable.Range(0, n).ToList();
        void Merge(int into, int from)
        {
            parts[into].AddRange(parts[from]);
            live.Remove(from);
            foreach (int z in live)
            {
                if (z == into) continue;
                linked[into, z] = linked[z, into] = linked[into, z] + linked[from, z];
                best[into, z] = best[z, into] = Math.Max(best[into, z], best[from, z]);
                shared[into, z] = shared[z, into] = Math.Max(shared[into, z], shared[from, z]);
            }
        }

        while (true)
        {
            (int X, int Y) top = (-1, -1);
            var rank = (Linked: 0.0, Shared: 0.0, Best: 0.0);
            foreach (int x in live)
                foreach (int y in live)
                {
                    if (x >= y || linked[x, y] == 0) continue;
                    var candidate = (linked[x, y] / ((double)parts[x].Count * parts[y].Count), shared[x, y], best[x, y]);
                    if (candidate.Item1 >= MinLinked && candidate.CompareTo(rank) > 0) (top, rank) = ((x, y), candidate);
                }
            if (top.X < 0) break;
            Merge(top.X, top.Y);
        }

        // A method left alone stays in the report next to the methods it resembles most. All places are chosen before
        // anything moves, otherwise such methods would attach to each other and form a chain again.
        var homes = live.Where(x => parts[x].Count == 1).Select(x => (Method: x, Home: live.Where(y => y != x && linked[x, y] > 0)
            .OrderByDescending(y => linked[x, y] / (double)parts[y].Count).ThenByDescending(y => best[x, y]).FirstOrDefault(-1))).ToList();
        foreach (var (method, home) in homes)
            if (home >= 0) Merge(home, method);
        foreach (int x in live) parts[x].Sort();
        return [.. live.Select(x => parts[x])];
    }

    /// <summary>Part of the methods similar to either side that are similar to both. Low for a pair that is only
    /// a bridge between two groups, however similar the pair itself is.</summary>
    private static double[,] SharedNeighbours(List<List<int>> parts, int[,] linked)
    {
        int n = parts.Count;
        var shared = new double[n, n];
        for (int x = 0; x < n; x++)
            for (int y = x + 1; y < n; y++)
            {
                if (linked[x, y] == 0) continue;
                int both = 0, either = 0;
                for (int z = 0; z < n; z++)
                {
                    bool nearX = z == x || linked[x, z] > 0, nearY = z == y || linked[y, z] > 0;
                    if (nearX || nearY) either += parts[z].Count;
                    if (nearX && nearY) both += parts[z].Count;
                }
                shared[x, y] = shared[y, x] = both / (double)either;
            }
        return shared;
    }
}
