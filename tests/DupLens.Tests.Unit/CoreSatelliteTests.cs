using DupLens.Core;

namespace DupLens.Tests.Unit;

/// <summary>P0 (review-38a44d6): confirmed pair graph + core/satellites — weakly attached members
/// must not dilute the core verdict/priority, and the pair graph must survive in the family.</summary>
public sealed class CoreSatelliteTests
{
    private static readonly string[] S1 = TestUnits.Stream(100, 1);
    private static readonly ExtractedUnit A = TestUnits.FromTokens("A", S1);
    private static ExtractedUnit Copy(string symbol) => A with { Info = A.Info with { SymbolKey = symbol, Name = symbol } };

    private static ExtractedUnit Gapped(string symbol)
    {
        string[] tokens = [.. S1.Take(50), "zz", "yy", .. S1.Skip(50)];
        var u = TestUnits.FromTokens(symbol, tokens);
        return u with { Info = u.Info with { SymbolKey = symbol, Name = symbol } };
    }

    [Test]
    public async Task FamilyCore_PrefersLargestExactClass()
    {
        var units = new[] { Copy("A"), Copy("B"), Gapped("D") };
        var core = FamilyCore.Compute([0, 1, 2], units, [new FamilyCore.Edge(0, 2, 0.8)]);
        await Assert.That(core!.SequenceEqual([0, 1])).IsTrue();
    }

    [Test]
    public async Task FamilyCore_CliqueWithoutClass_SeedsStrongestEdge()
    {
        var units = new[] { Gapped("A"), Gapped("B"), Gapped("C"), Gapped("D") };
        // A–B 0.7, B–C 0.9 (strongest), C–D 0.8; A–C and B–D unconfirmed.
        var edges = new[]
        {
            new FamilyCore.Edge(0, 1, 0.7),
            new FamilyCore.Edge(1, 2, 0.9),
            new FamilyCore.Edge(2, 3, 0.8),
        };
        await Assert.That(FamilyCore.Compute([0, 1, 2, 3], units, edges)!.SequenceEqual([1, 2])).IsTrue();
        // Closing A–C makes {A,B,C} a clique; D stays a satellite.
        var closed = edges.Concat([new FamilyCore.Edge(0, 2, 0.75)]).ToList();
        await Assert.That(FamilyCore.Compute([0, 1, 2, 3], units, closed)!.SequenceEqual([0, 1, 2])).IsTrue();
    }

    [Test]
    public async Task Grouper_ExactClassPlusWeakAttachment_CoreVerdictNotDiluted()
    {
        var d = Gapped("D") with { Refs = [new SymbolRef("M:System.Console.WriteLine(System.String)", EdgeKind.Calls)] };
        var families = DuplicateGrouper.Group([Copy("A"), Copy("B"), d], TestsMode.Separate);
        var f = families.Single();

        await Assert.That(f.Kind).IsEqualTo(CloneKind.ExactT1); // Copy keeps the raw hash; renames differ only in shape
        await Assert.That(f.Members.Count).IsEqualTo(3);
        await Assert.That(f.Satellites!.SequenceEqual(["P · D"])).IsTrue();
        await Assert.That(f.CoreMembers.Count).IsEqualTo(2);

        // Pair graph survives: the exact class edge plus verified T3 edges to the satellite.
        await Assert.That(f.Edges).IsNotNull();
        await Assert.That(f.Edges!).Contains(e => e.Kind == CloneKind.ExactT1 && e.Evidence is null);
        await Assert.That(f.Edges!).Contains(e => e.Kind == CloneKind.GappedT3 && e.Evidence is not null);

        // Verdict and priority come from the core: the satellite's extra call changes nothing.
        var ranked = Recommendations.Rank(families).Single();
        await Assert.That(ranked.Review).IsEqualTo(ReviewLevel.Extract);
        await Assert.That(ranked.Priority).IsEqualTo(DuplicateGrouper.ComputePriority(f.CoreMembers, 0, 1.0));
        await Assert.That(ranked.Hint).Contains("Satellites");
    }

    [Test]
    public async Task Grouper_PureExactClass_NoSatellites()
    {
        var f = DuplicateGrouper.Group([Copy("A"), Copy("B"), Copy("C")], TestsMode.Separate).Single();
        await Assert.That(f.Satellites).IsNull();
        await Assert.That(f.CoreMembers.Count).IsEqualTo(3);
        await Assert.That(f.Edges!.Count).IsEqualTo(3); // full clique materialized
    }

    [Test]
    public async Task Grouper_GappedPair_CoreIsBothMembers()
    {
        var f = DuplicateGrouper.Group([Copy("A"), Gapped("B")], TestsMode.Separate).Single();
        await Assert.That(f.Kind).IsEqualTo(CloneKind.GappedT3);
        await Assert.That(f.Satellites).IsNull();
        await Assert.That(f.EvidencePair).IsNotNull();
        await Assert.That(f.Edges!).HasSingleItem();
    }

    [Test]
    public async Task CoreExtract_WithSatellite_BlocksOnEmptyBaseline()
    {
        string dir = Path.Combine(Path.GetTempPath(), "duplens-core-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            var empty = new ScanResult([], 0, 0, 0, TimeSpan.Zero, false, "msbuild", [], []);
            await new DupLens.Reporting.JsonReportWriter().WriteAsync(empty, dir, CancellationToken.None);
            string baseline = Path.Combine(dir, "duplens-report.json");

            var d = Gapped("D") with { Refs = [new SymbolRef("M:System.Console.WriteLine(System.String)", EdgeKind.Calls)] };
            var families = DuplicateGrouper.Group([Copy("A"), Copy("B"), d], TestsMode.Separate);
            var compared = FamilyComparison.Compare(baseline, Recommendations.Rank(families));
            await Assert.That(compared.Single().BlocksNewCode).IsTrue();
        }
        finally
        {
            try { Directory.Delete(dir, recursive: true); } catch { /* best effort */ }
        }
    }
}
