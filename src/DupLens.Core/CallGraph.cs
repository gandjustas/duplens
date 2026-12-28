namespace DupLens.Core;

/// <summary>
/// In-memory call graph built from extracted Refs (§6). Fan-in = number of distinct caller units
/// per callee symbol; callers drive candidate expansion ("clones run in packs"). The graph is always
/// available, including from cache, and is approximate: only extracted units count as callers.
/// </summary>
public sealed class CallGraph
{
    private readonly Dictionary<string, HashSet<int>> _callers; // callee doc id → caller unit indices

    private CallGraph(Dictionary<string, HashSet<int>> callers) => _callers = callers;

    public static CallGraph Build(IReadOnlyList<ExtractedUnit> units)
    {
        var callers = new Dictionary<string, HashSet<int>>(StringComparer.Ordinal);
        for (int i = 0; i < units.Count; i++)
        {
            if (units[i].Refs.IsDefaultOrEmpty) continue;
            foreach (var r in units[i].Refs)
            {
                if (r.Kind != EdgeKind.Calls) continue;
                if (!callers.TryGetValue(r.CalleeDocId, out var set)) callers[r.CalleeDocId] = set = [];
                set.Add(i);
            }
        }
        return new CallGraph(callers);
    }

    public IReadOnlyCollection<int> Callers(string symbolDocId) =>
        _callers.TryGetValue(symbolDocId, out var set) ? set : Array.Empty<int>();

    /// <summary>Fan-in of a unit: how many distinct units call its symbol.</summary>
    public int UnitFanIn(ExtractedUnit unit) => Callers(unit.Info.SymbolKey).Count;

    /// <summary>LCA-based refactor location (§6): SameType → private, SameProject → internal,
    /// common ancestor project → there, none → a new shared project.</summary>
    public static string RefactorLocation(
        IReadOnlyList<ExtractedUnit> members,
        IReadOnlyDictionary<string, IReadOnlyList<string>>? projectReferences,
        IReadOnlyDictionary<string, IReadOnlyList<string>>? linkedSources = null) =>
        Placement(members, projectReferences, linkedSources).Location;

    /// <summary>The refactor location together with the boundary it crosses.</summary>
    public static (RefactorScope Scope, string Location) Placement(
        IReadOnlyList<ExtractedUnit> members,
        IReadOnlyDictionary<string, IReadOnlyList<string>>? projectReferences,
        IReadOnlyDictionary<string, IReadOnlyList<string>>? linkedSources = null)
    {
        var owners = members.Select(m => m.Info.OwnerType).Distinct(StringComparer.Ordinal).ToList();
        if (owners.Count == 1 && members.All(m => m.Info.ProjectName == members[0].Info.ProjectName))
            return (RefactorScope.SameType, Strings.Location_Private.With(owners[0]));

        var projects = members.Select(m => m.Info.ProjectName).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        if (projects.Count == 1)
            return (RefactorScope.SameProject, Strings.Location_Internal.With(projects[0]));

        if (projectReferences is { Count: > 0 })
        {
            var lca = LowestCommonAncestor(projects, projectReferences);
            if (lca is not null)
                return (RefactorScope.CommonDependency, Strings.Location_Shared.With(lca));
        }

        // A8: no common project dependency, but the projects may already link source from a shared
        // folder (Compile Include … Link) — recommend that existing shared source, not a new project.
        if (linkedSources is { Count: > 0 })
        {
            var common = CommonLinkedDir(projects, linkedSources);
            if (common is not null)
                return (RefactorScope.LinkedSource, Strings.Location_Linked.With(Path.GetFileName(common)));
        }
        return (RefactorScope.NewDependency, Strings.Location_NewProject);
    }

    /// <summary>A linked-source directory shared by all member projects (A8).</summary>
    private static string? CommonLinkedDir(
        List<string> projects, IReadOnlyDictionary<string, IReadOnlyList<string>> linkedSources)
    {
        HashSet<string>? common = null;
        foreach (var p in projects)
        {
            if (!linkedSources.TryGetValue(p, out var dirs) || dirs.Count == 0) return null;
            var set = new HashSet<string>(dirs, StringComparer.OrdinalIgnoreCase);
            if (common is null) common = set;
            else common.IntersectWith(set);
            if (common.Count == 0) return null;
        }
        return common is { Count: > 0 } ? common.OrderBy(x => x, StringComparer.OrdinalIgnoreCase).First() : null;
    }

    /// <summary>A project reachable from all member projects via ProjectReference (a common dependency).
    /// Picks the one closest to the members (shallowest combined distance).</summary>
    private static string? LowestCommonAncestor(
        List<string> projects, IReadOnlyDictionary<string, IReadOnlyList<string>> refs)
    {
        // reachable[p] = set of projects p depends on (transitively), including itself
        var reachable = new Dictionary<string, HashSet<string>>(StringComparer.OrdinalIgnoreCase);
        foreach (var p in projects) reachable[p] = Reach(p, refs);

        var common = new HashSet<string>(reachable[projects[0]], StringComparer.OrdinalIgnoreCase);
        foreach (var p in projects.Skip(1)) common.IntersectWith(reachable[p]);
        if (common.Count == 0) return null;

        // prefer the ancestor with the smallest total distance from the member projects
        return common.OrderBy(c => projects.Sum(p => Distance(p, c, refs))).ThenBy(c => c, StringComparer.OrdinalIgnoreCase).First();
    }

    private static HashSet<string> Reach(string start, IReadOnlyDictionary<string, IReadOnlyList<string>> refs)
    {
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { start };
        var stack = new Stack<string>();
        stack.Push(start);
        while (stack.Count > 0)
        {
            var cur = stack.Pop();
            if (!refs.TryGetValue(cur, out var next)) continue;
            foreach (var n in next)
                if (seen.Add(n)) stack.Push(n);
        }
        return seen;
    }

    private static int Distance(string from, string to, IReadOnlyDictionary<string, IReadOnlyList<string>> refs)
    {
        if (string.Equals(from, to, StringComparison.OrdinalIgnoreCase)) return 0;
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { from };
        var queue = new Queue<(string Node, int D)>();
        queue.Enqueue((from, 0));
        while (queue.Count > 0)
        {
            var (cur, d) = queue.Dequeue();
            if (!refs.TryGetValue(cur, out var next)) continue;
            foreach (var n in next)
            {
                if (string.Equals(n, to, StringComparison.OrdinalIgnoreCase)) return d + 1;
                if (seen.Add(n)) queue.Enqueue((n, d + 1));
            }
        }
        return int.MaxValue;
    }
}
