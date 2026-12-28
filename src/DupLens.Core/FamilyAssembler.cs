namespace DupLens.Core;

/// <summary>Builds families from confirmed pairs, identically for the T1–T3 grouper and the T4 stage:
/// core and satellites, strongest pair, fan-in, priority and refactor location.</summary>
public sealed class FamilyAssembler(
    IReadOnlyList<ExtractedUnit> units, CallGraph graph, DetectionProfile profile,
    IReadOnlyDictionary<string, IReadOnlyList<string>>? projectReferences,
    IReadOnlyDictionary<string, IReadOnlyList<string>>? linkedSources)
{
    /// <param name="members">Unit indices of one connected component.</param>
    /// <param name="edges">Confirmed pairs inside the component.</param>
    /// <param name="hint">Hint text for the computed refactor location.</param>
    public CloneFamily Assemble(CloneKind kind, IReadOnlyList<int> members, IReadOnlyList<ConfirmedPair> edges, Func<string, string> hint)
    {
        var memberUnits = members.Select(i => units[i]).ToList();
        var core = FamilyCore.Compute(members, units,
            edges.Select(e => new FamilyCore.Edge(e.A, e.B, e.Evidence?.Score ?? 1.0)).ToList());
        var coreSet = core.ToHashSet();
        var coreUnits = core.Select(i => units[i]).ToList();
        var coreEdges = edges.Where(e => coreSet.Contains(e.A) && coreSet.Contains(e.B)).ToList();
        var satellites = members.Where(i => !coreSet.Contains(i)).Select(Id).ToList();

        int fanIn = core.Max(i => graph.UnitFanIn(units[i]));
        double maxScore = coreEdges.Select(e => e.Evidence?.Score ?? 1.0).DefaultIfEmpty(1.0).Max();
        var (scope, location) = CallGraph.Placement(memberUnits, projectReferences, linkedSources);
        var strongest = coreEdges.Where(e => e.Evidence is not null)
            .OrderByDescending(e => e.Evidence!.Score).ThenBy(e => e.A).ThenBy(e => e.B).FirstOrDefault();

        return new CloneFamily(
            kind, memberUnits, DuplicateGrouper.ComputePriority(coreUnits, fanIn, maxScore, profile), hint(location),
            memberUnits.All(m => m.Info.IsTest), strongest?.Evidence, strongest?.Fragments,
            DuplicateGrouper.FamilyFingerprint(memberUnits), FanIn: fanIn, RefactorLocation: location,
            EvidencePair: strongest is null ? null : new MemberPair(Id(strongest.A), Id(strongest.B)),
            Edges: edges.Select(e => new CloneEdge(Id(e.A), Id(e.B), e.Kind, e.Evidence, e.Fragments)).ToList(),
            Satellites: satellites.Count > 0 ? satellites : null, Scope: scope);
    }

    /// <summary>Similar skeleton, different behavior: informational, never blocks.</summary>
    public CloneFamily AssembleDivergent(DivergentPair pair)
    {
        var members = new List<ExtractedUnit> { units[pair.A], units[pair.B] };
        return new CloneFamily(
            CloneKind.BehaviorDivergent, members,
            Math.Round(DuplicateGrouper.ComputePriority(members, 0, pair.Evidence.Score, profile) * 0.3, 1),
            Strings.Hint_Divergent.With(pair.Difference),
            members.All(m => m.Info.IsTest), pair.Evidence, pair.Fragments,
            DuplicateGrouper.FamilyFingerprint(members),
            EvidencePair: new MemberPair(Id(pair.A), Id(pair.B)),
            Edges: [new CloneEdge(Id(pair.A), Id(pair.B), CloneKind.BehaviorDivergent, pair.Evidence)]);
    }

    /// <summary>Connected components in order of their first member.</summary>
    public static Dictionary<int, List<int>> Components(UnionFind uf, int count)
    {
        var components = new Dictionary<int, List<int>>();
        for (int i = 0; i < count; i++)
        {
            int root = uf.Find(i);
            if (!components.TryGetValue(root, out var list)) components[root] = list = [];
            list.Add(i);
        }
        return components;
    }

    /// <summary>Confirmed pairs by component root; pairs across components are left out.</summary>
    public static ILookup<int, ConfirmedPair> ByComponent(UnionFind uf, IEnumerable<ConfirmedPair> pairs) =>
        pairs.Where(p => uf.Find(p.A) == uf.Find(p.B)).ToLookup(p => uf.Find(p.A));

    private string Id(int i) => MemberId.Of(units[i]);
}
