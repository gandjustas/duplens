namespace DupLens.Core;

/// <summary>Findings that share a pair of copied types are one decision: extracting the common part of two
/// services settles all their duplicated methods at once. Such findings form a topic and stand together
/// in reports, so ten copies from the same two classes do not push ten other places down the list.</summary>
public static class Topics
{
    /// <summary>A family across more types than this is a pattern of the code base, not a pair of copied classes.</summary>
    private const int MaxTypes = 24;

    /// <summary>Orders the findings: a topic takes the place of its best finding, the rest follow it.</summary>
    public static IReadOnlyList<CloneFamily> Order(IReadOnlyList<CloneFamily> families)
    {
        var links = new UnionFind(families.Count);
        var seen = new Dictionary<(string, string, bool, bool), int>();
        for (int i = 0; i < families.Count; i++)
        {
            var f = families[i];
            if (!Baseline.IsLogical(f)) continue;
            var types = f.CoreMembers.Select(m => m.Info.ProjectName + "|" + m.Info.OwnerType).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToList();
            if (types.Count > MaxTypes) continue;
            for (int a = 0; a < types.Count; a++)
                for (int b = a + 1; b < types.Count; b++)
                    if (!seen.TryAdd((types[a], types[b], f.IsTest, f.IsMixed), i))
                        links.Union(seen[(types[a], types[b], f.IsTest, f.IsMixed)], i);
        }

        return families.Select((f, i) => (Family: f, Root: links.Find(i))).GroupBy(x => x.Root, x => x.Family)
            .Select(g => g.OrderBy(f => f.Review).ThenByDescending(f => f.Priority).ToList())
            .OrderBy(topic => topic[0].Review).ThenByDescending(topic => topic[0].Priority)
            .SelectMany(topic => topic.Count == 1 ? topic : topic.Select(f => f with { Topic = topic[0].FamilyFingerprint.ToHex() }))
            .ToList();
    }

    /// <summary>Consecutive findings of one topic; a finding without a topic is a group of its own.</summary>
    public static IEnumerable<IReadOnlyList<CloneFamily>> Group(IEnumerable<CloneFamily> ordered)
    {
        var current = new List<CloneFamily>();
        foreach (var f in ordered)
        {
            if (current.Count > 0 && (f.Topic is null || f.Topic != current[0].Topic))
            {
                yield return current;
                current = [];
            }
            current.Add(f);
        }
        if (current.Count > 0) yield return current;
    }

    /// <summary>Short names of the types the topic is about, most frequent first.</summary>
    public static IReadOnlyList<string> Types(IEnumerable<CloneFamily> topic) =>
        topic.SelectMany(f => f.CoreMembers.Select(m => m.Info.OwnerType.Split('.')[^1]).Distinct(StringComparer.Ordinal))
            .GroupBy(t => t, StringComparer.Ordinal).OrderByDescending(g => g.Count()).ThenBy(g => g.Key, StringComparer.Ordinal).Select(g => g.Key).ToList();
}
