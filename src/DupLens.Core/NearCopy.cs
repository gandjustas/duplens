namespace DupLens.Core;

/// <summary>Near copies linked by pairs. A method written five times is one place to look at, not ten pairs.</summary>
public sealed record NearCopyGroup(IReadOnlyList<CloneFamily> Pairs)
{
    public IReadOnlyList<ExtractedUnit> Members { get; } = Pairs.SelectMany(f => f.Members).DistinctBy(m => m.Info).ToList();

    public bool IsTest => Pairs[0].IsTest;
}

/// <summary>Methods with different behavior that are still one text with a few other names: the same steps call
/// DisplayAsync here and EditAsync there. The difference can become a parameter, so the pair deserves a look.
/// Methods that differ only in operators or keywords compute something else and stay informational.</summary>
public static class NearCopy
{
    /// <summary>Part of the longer method that both share, in order.</summary>
    private const double MinCommon = 0.9;

    private const int MinTokens = CommonFragment.MinTokens;

    /// <summary>SyntaxKind.IdentifierToken; this project does not reference Roslyn.</summary>
    private const ushort Identifier = 8508;

    /// <summary>The finding got the verdict "near copy" from <see cref="Recommendations"/>.</summary>
    public static bool IsRaised(CloneFamily f) => f is { Kind: CloneKind.BehaviorDivergent, Review: ReviewLevel.Inspect };

    /// <summary>Raised pairs as groups: main code first, then by the priority of the best pair.</summary>
    public static IReadOnlyList<NearCopyGroup> Groups(IEnumerable<CloneFamily> families)
    {
        var pairs = families.Where(IsRaised).OrderByDescending(f => f.Priority).ToList();
        return UnionFind.Connected(pairs, f => f.Members.Select(m => m.Info))
            .Select(g => new NearCopyGroup(g)).OrderBy(g => g.IsTest).ThenByDescending(g => g.Pairs[0].Priority).ToList();
    }

    public static bool Is(ExtractedUnit a, ExtractedUnit b)
    {
        if (a.Tokens.IsDefaultOrEmpty || b.Tokens.IsDefaultOrEmpty) return false;
        int shorter = Math.Min(a.Tokens.Length, b.Tokens.Length), longer = Math.Max(a.Tokens.Length, b.Tokens.Length);
        if (shorter < MinTokens || shorter < MinCommon * longer) return false;
        // common ≥ MinCommon·longer, and every token outside the common part is one edit
        int limit = shorter + longer - 2 * (int)Math.Ceiling(MinCommon * longer);
        return Edits(a, b, limit) is { } edits && (edits == 0 || NamesDiffer(a, b));
    }

    /// <summary>Insertions and deletions that turn one token stream into the other, or null above the limit (Myers, O(n·limit)).</summary>
    private static int? Edits(ExtractedUnit a, ExtractedUnit b, int limit)
    {
        int n = a.Tokens.Length, m = b.Tokens.Length, offset = limit + 1;
        var furthest = new int[2 * limit + 3];
        for (int d = 0; d <= limit; d++)
            for (int k = -d; k <= d; k += 2)
            {
                int x = k == -d || (k != d && furthest[offset + k - 1] < furthest[offset + k + 1])
                    ? furthest[offset + k + 1] : furthest[offset + k - 1] + 1;
                int y = x - k;
                while (x < n && y < m && a.Tokens[x].Kind == b.Tokens[y].Kind && a.Tokens[x].Text == b.Tokens[y].Text) (x, y) = (x + 1, y + 1);
                furthest[offset + k] = x;
                if (x >= n && y >= m) return d;
            }
        return null;
    }

    private static bool NamesDiffer(ExtractedUnit a, ExtractedUnit b)
    {
        static IEnumerable<string> Names(ExtractedUnit u) => u.Tokens
            .Where(t => t.Kind == Identifier && !t.Text.StartsWith('$')).Select(t => t.Text).Order(StringComparer.Ordinal);
        return !Names(a).SequenceEqual(Names(b), StringComparer.Ordinal);
    }
}
