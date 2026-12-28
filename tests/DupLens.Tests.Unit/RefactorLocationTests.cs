using DupLens.Core;

namespace DupLens.Tests.Unit;

public class RefactorLocationTests
{
    private static readonly string[] S = TestUnits.Stream(40, 1);

    private static (ExtractedUnit A, ExtractedUnit B) CrossProject()
    {
        var a = TestUnits.FromTokens("a", S, project: "ProjA");
        var b = TestUnits.FromTokens("b", S, project: "ProjB");
        a = a with { Info = a.Info with { OwnerType = "TA" } };
        b = b with { Info = b.Info with { OwnerType = "TB" } };
        return (a, b);
    }

    [Test]
    public async Task RefactorLocation_CommonLinkedSource_RecommendsExistingShared()
    {
        var (a, b) = CrossProject();
        var linked = new Dictionary<string, IReadOnlyList<string>>
        {
            ["ProjA"] = new[] { "/repo/src/Shared" },
            ["ProjB"] = new[] { "/repo/src/Shared" },
        };
        var loc = CallGraph.RefactorLocation(new[] { a, b }, null, linked);
        await Assert.That(loc).Contains("existing shared source");
        await Assert.That(loc).Contains("Shared");
    }

    [Test]
    public async Task RefactorLocation_NoLinkedSource_SuggestsNewSharedProject()
    {
        var (a, b) = CrossProject();
        var loc = CallGraph.RefactorLocation(new[] { a, b }, null, null);
        await Assert.That(loc).Contains("new shared project");
    }

    [Test]
    public async Task RefactorLocation_DisjointLinkedSources_SuggestsNewSharedProject()
    {
        var (a, b) = CrossProject();
        var linked = new Dictionary<string, IReadOnlyList<string>>
        {
            ["ProjA"] = new[] { "/repo/src/SharedA" },
            ["ProjB"] = new[] { "/repo/src/SharedB" },
        };
        var loc = CallGraph.RefactorLocation(new[] { a, b }, null, linked);
        await Assert.That(loc).Contains("new shared project");
    }
}
