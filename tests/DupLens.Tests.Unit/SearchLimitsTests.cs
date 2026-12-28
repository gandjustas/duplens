using DupLens.Core;

namespace DupLens.Tests.Unit;

public class SearchLimitsTests
{
    private static readonly string[] Body = TestUnits.Stream(80, 1);

    [Test]
    public async Task ReachedCandidateLimit_IsReported()
    {
        // The budget is checked after every 512 methods.
        var units = Enumerable.Range(0, 300).SelectMany(i =>
        {
            string[] body = [.. Enumerable.Range(0, 40).Select(k => $"b{i}_{k}")];
            return new[] { TestUnits.FromTokens("a" + i, body), TestUnits.FromTokens("b" + i, [.. body.Take(20), "gap", .. body.Skip(20)]) };
        }).ToList();
        var warnings = new List<string>();
        DuplicateGrouper.Group(units, TestsMode.Separate, limits: new GroupingLimits(MaxCandidatePairs: 1), warnings: warnings);
        await Assert.That(warnings).HasSingleItem(w => w.Contains("candidate pairs", StringComparison.Ordinal));

        warnings.Clear();
        DuplicateGrouper.Group(units, TestsMode.Separate, warnings: warnings);
        await Assert.That(warnings).IsEmpty();
    }

    [Test]
    public async Task FanInCap_FromProfile_AppliesToSyntacticFamilies()
    {
        var a = TestUnits.FromTokens("a", Body);
        var b = TestUnits.FromTokens("b", Body);
        var callers = Enumerable.Range(0, 5).Select(i => TestUnits.FromTokens("caller" + i, TestUnits.Stream(40, 1000 + 100 * i)) with
        {
            Refs = [new SymbolRef(a.Info.SymbolKey, EdgeKind.Calls)],
        });
        ExtractedUnit[] units = [a, b, .. callers];
        double Priority(int cap) => DuplicateGrouper.Group(units, TestsMode.Separate, DetectionProfile.Default with { FanInCap = cap })
            .Single(f => f.Members.Contains(a)).Priority;
        await Assert.That(Priority(0) < Priority(16)).IsTrue();
    }
}
