using System.Collections.Immutable;
using DupLens.Core;

namespace DupLens.Tests.Unit;

public class GraphTests
{
    private static readonly string[] S1 = TestUnits.Stream(90, 1);
    private static readonly string[] S2 = TestUnits.Stream(90, 777);

    private static ExtractedUnit WithRefs(ExtractedUnit u, params string[] callees) =>
        u with { Refs = callees.Select(c => new SymbolRef(c, EdgeKind.Calls)).ToImmutableArray() };

    [Test]
    public async Task FanIn_CountsDistinctCallers()
    {
        var a = TestUnits.FromTokens("a", S1);
        var ca = WithRefs(TestUnits.FromTokens("ca", S2), "M:a", "M:a"); // calls a twice → counted once
        var cb = WithRefs(TestUnits.FromTokens("cb", S2), "M:a");
        var graph = CallGraph.Build([a, ca, cb]);
        await Assert.That(graph.UnitFanIn(a)).IsEqualTo(2); // a called by ca and cb
        await Assert.That(graph.Callers("M:a").Count).IsEqualTo(2);
    }

    [Test]
    public async Task RefactorLocation_SameType_Private()
    {
        var a = TestUnits.FromTokens("a", S1) with { Info = TestUnits.FromTokens("a", S1).Info with { OwnerType = "N.T" } };
        var b = TestUnits.FromTokens("b", S1) with { Info = TestUnits.FromTokens("b", S1).Info with { OwnerType = "N.T" } };
        await Assert.That(CallGraph.RefactorLocation([a, b], null)).Contains("private method in N.T");
    }

    [Test]
    public async Task RefactorLocation_CommonDependency_SharedHelper()
    {
        var a = TestUnits.FromTokens("a", S1, project: "AppA");
        var b = TestUnits.FromTokens("b", S1, project: "AppB");
        a = a with { Info = a.Info with { OwnerType = "TA" } };
        b = b with { Info = b.Info with { OwnerType = "TB" } };
        var refs = new Dictionary<string, IReadOnlyList<string>>
        {
            ["AppA"] = new[] { "Shared" },
            ["AppB"] = new[] { "Shared" },
            ["Shared"] = Array.Empty<string>(),
        };
        await Assert.That(CallGraph.RefactorLocation([a, b], refs)).Contains("Shared");
    }

    [Test]
    public async Task RefactorLocation_NoCommonDependency_NewSharedProject()
    {
        var a = TestUnits.FromTokens("a", S1, project: "AppA");
        var b = TestUnits.FromTokens("b", S1, project: "AppB");
        a = a with { Info = a.Info with { OwnerType = "TA" } };
        b = b with { Info = b.Info with { OwnerType = "TB" } };
        var refs = new Dictionary<string, IReadOnlyList<string>>
        {
            ["AppA"] = Array.Empty<string>(),
            ["AppB"] = Array.Empty<string>(),
        };
        await Assert.That(CallGraph.RefactorLocation([a, b], refs)).Contains("new shared project");
    }

    [Test]
    public async Task Priority_FanInBoosts()
    {
        var members = new List<ExtractedUnit> { TestUnits.FromTokens("a", S1), TestUnits.FromTokens("b", S1) };
        double low = DuplicateGrouper.ComputePriority(members, fanIn: 0, maxScore: 1);
        double high = DuplicateGrouper.ComputePriority(members, fanIn: 30, maxScore: 1);
        await Assert.That(high > low).IsTrue();
        await Assert.That(low > 0).IsTrue(); // uncalled methods are not zeroed
    }

    [Test]
    public async Task CallerClones_GroupedViaGraphExpansion()
    {
        // A≈B gapped clones; CA≈CB gapped clones that call A and B respectively.
        var bTokens = S1.Take(45).Concat(new[] { "zz", "yy" }).Concat(S1.Skip(45)).ToArray();
        var a = TestUnits.FromTokens("a", S1);
        var b = TestUnits.FromTokens("b", bTokens);
        var cbTokens = S2.Take(45).Concat(new[] { "qq" }).Concat(S2.Skip(45)).ToArray();
        var ca = WithRefs(TestUnits.FromTokens("ca", S2), "M:a");
        var cb = WithRefs(TestUnits.FromTokens("cb", cbTokens), "M:b");

        var families = DuplicateGrouper.Group([a, b, ca, cb], TestsMode.Separate);
        await Assert.That(families).Contains(f => f.Members.Any(m => m.Info.Name == "ca") && f.Members.Any(m => m.Info.Name == "cb"));
        var abFamily = families.First(f => f.Members.Any(m => m.Info.Name == "a"));
        await Assert.That(abFamily.FanIn >= 1).IsTrue(); // a is called by ca
    }
}
