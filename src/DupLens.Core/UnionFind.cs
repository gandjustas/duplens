namespace DupLens.Core;

/// <summary>Union-find with path compression and union by rank — families are connected components.</summary>
public sealed class UnionFind
{
    private readonly int[] _parent;
    private readonly int[] _rank;

    public UnionFind(int n)
    {
        _parent = new int[n];
        _rank = new int[n];
        for (int i = 0; i < n; i++) _parent[i] = i;
    }

    public int Find(int x)
    {
        while (_parent[x] != x)
        {
            _parent[x] = _parent[_parent[x]];
            x = _parent[x];
        }
        return x;
    }

    public bool Union(int a, int b)
    {
        int ra = Find(a), rb = Find(b);
        if (ra == rb) return false;
        if (_rank[ra] < _rank[rb]) (ra, rb) = (rb, ra);
        _parent[rb] = ra;
        if (_rank[ra] == _rank[rb]) _rank[ra]++;
        return true;
    }

    /// <summary>Pairs of methods that are linked by common methods. Groups and pairs keep the order of the first ones.</summary>
    internal static IEnumerable<List<T>> Connected<T>(IReadOnlyList<T> pairs, Func<T, IEnumerable<UnitInfo>> methodsOf)
    {
        var links = new UnionFind(pairs.Count);
        var firstPair = new Dictionary<UnitInfo, int>();
        for (int i = 0; i < pairs.Count; i++)
            foreach (var method in methodsOf(pairs[i]))
                if (!firstPair.TryAdd(method, i)) links.Union(firstPair[method], i);
        return pairs.Select((p, i) => (Pair: p, Root: links.Find(i))).GroupBy(x => x.Root, x => x.Pair).Select(g => g.ToList());
    }
}
