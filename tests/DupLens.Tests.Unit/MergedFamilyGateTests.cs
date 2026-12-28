using DupLens.Core;
using DupLens.Reporting;

namespace DupLens.Tests.Unit;

/// <summary>Regressions for review-48a3ede: complete pair graph, per-pair kinds,
/// multi-family baseline comparison (merge/split), local-function labels, all blocking subgroups.</summary>
[Arguments(BaselineFile.Current)]
[Arguments(BaselineFile.Legacy)]
public sealed class MergedFamilyGateTests(string schema) : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "duplens-r48-" + Guid.NewGuid().ToString("N"));
    private static readonly string[] S1 = TestUnits.Stream(100, 1);
    private static readonly ExtractedUnit A = TestUnits.FromTokens("A", S1);

    private static ExtractedUnit Copy(string symbol) => A with { Info = A.Info with { SymbolKey = symbol, Name = symbol } };

    private static ExtractedUnit Gapped(string symbol, int at, string[] insert)
    {
        string[] tokens = [.. S1.Take(at), .. insert, .. S1.Skip(at)];
        var u = TestUnits.FromTokens(symbol, tokens);
        return u with { Info = u.Info with { SymbolKey = symbol, Name = symbol } };
    }

    private static CloneFamily Family(params ExtractedUnit[] members) =>
        new(CloneKind.ExactT1, members, 1, "", false);

    private Task<string> BaselineAsync(params CloneFamily[] families) => BaselineFile.WriteAsync(_dir, schema, families);

    [Test]
    public async Task MergedFamilies_KnownPairsFromDifferentBaselines_DoNotBlock()
    {
        // Baseline: two separate exact pairs. Current: one merged family (T3 bridge), no new exact pair.
        var c = Gapped("C", 50, ["zz", "yy"]);
        string baseline = await BaselineAsync(Family(Copy("A"), Copy("B")), Family(c, Copy("D") with { ShapeHash = c.ShapeHash, RawTokenHash = c.RawTokenHash, ContentSig = c.ContentSig }));
        var d = c with { Info = c.Info with { SymbolKey = "D", Name = "D" } };
        var current = DuplicateGrouper.Group([Copy("A"), Copy("B"), c, d], TestsMode.Separate);
        var f = Recommendations.Rank(current).Single();
        await Assert.That(f.Members.Count).IsEqualTo(4);                    // merged into one family
        await Assert.That(f.ExactSubgroups!.Count).IsEqualTo(2);            // {A,B} and {C,D}

        var compared = FamilyComparison.Compare(baseline, Recommendations.Rank(current)).Single();
        await Assert.That(compared.BlocksNewCode).IsFalse();
    }

    [Test]
    public async Task NewExactLinkAcrossBaselineGroups_Blocks()
    {
        var cOld = Gapped("C", 50, ["zz", "yy"]);
        var dOld = cOld with { Info = cOld.Info with { SymbolKey = "D", Name = "D" } };
        string baseline = await BaselineAsync(Family(Copy("A"), Copy("B")), Family(cOld, dOld));
        // C becomes an exact copy of A: the pair (A,C) exists in no baseline subgroup.
        var current = DuplicateGrouper.Group([Copy("A"), Copy("B"), Copy("C")], TestsMode.Separate);
        var compared = FamilyComparison.Compare(baseline, Recommendations.Rank(current)).Single();
        await Assert.That(compared.BlocksNewCode).IsTrue();
    }

    [Test]
    public async Task SplitFamily_KnownSubgroups_DoNotBlock()
    {
        string baseline = await BaselineAsync(Family(Copy("A"), Copy("B"), Copy("C"), Copy("D")));
        var current = DuplicateGrouper.Group([Copy("A"), Copy("B")], TestsMode.Separate)
            .Concat(DuplicateGrouper.Group([Copy("C"), Copy("D")], TestsMode.Separate)).ToList();
        var compared = FamilyComparison.Compare(baseline, Recommendations.Rank(current));
        await Assert.That(compared.Count).IsEqualTo(2);
        foreach (var f in compared)
        {
            await Assert.That(f.BlocksNewCode).IsFalse();
        }
    }

    [Test]
    public async Task SmallFamily_AllPassingPairs_RecordedNotJustSpanningEdges()
    {
        var b = Gapped("B", 50, ["zz", "yy"]);
        var c = Gapped("C", 25, ["qq", "rr"]);
        var f = DuplicateGrouper.Group([Copy("A"), b, c], TestsMode.Separate).Single();
        await Assert.That(f.Members.Count).IsEqualTo(3);
        await Assert.That(f.Edges!.Count).IsEqualTo(3);                     // all three pairs verified, not only the union edges
        await Assert.That(f.UnverifiedPairs).IsEqualTo(0);
    }

    [Test]
    public async Task ParametricClass_PerPairKinds_FromHashes()
    {
        ExtractedUnit V(string sym, Hash128 raw, Hash128 shape)
        {
            var u = TestUnits.FromTokens(sym, S1) with
            {
                RawTokenHash = raw, ShapeHash = shape, ShapeHashP = TestUnits.H("sp"),
            };
            return u with { Info = u.Info with { SymbolKey = sym, Name = sym } };
        }
        var a = V("A", TestUnits.H("r1"), TestUnits.H("s1"));
        var b = V("B", TestUnits.H("r1"), TestUnits.H("s1"));
        var c = V("C", TestUnits.H("r2"), TestUnits.H("s2"));
        var d = V("D", TestUnits.H("r2"), TestUnits.H("s2"));
        var f = DuplicateGrouper.Group([a, b, c, d], TestsMode.Separate).Single();

        await Assert.That(f.Kind).IsEqualTo(CloneKind.ExactT1);             // strongest pair
        await Assert.That(f.Edges!.Count).IsEqualTo(6);
        await Assert.That(f.Edges.Count(e => e.Kind == CloneKind.ExactT1)).IsEqualTo(2);   // A↔B, C↔D
        await Assert.That(f.Edges.Count(e => e.Kind == CloneKind.ParametricT2P)).IsEqualTo(4); // cross pairs
    }

    [Test]
    public async Task LocalFunctions_LabelledByUnitName_WithParentType()
    {
        var u1 = TestUnits.FromTokens("Id", S1);
        u1 = u1 with { Info = u1.Info with { SymbolKey = "M:Ns.DuplicateGrouper.GroupCore()", Name = "Id" } };
        var u2 = TestUnits.FromTokens("Id", S1);
        u2 = u2 with { Info = u2.Info with { SymbolKey = "M:Ns.SemanticStage.Search()", Name = "Id" } };
        var labels = MemberLabels.Format(
            ["P · M:Ns.DuplicateGrouper.GroupCore()", "P · M:Ns.SemanticStage.Search()"], [u1, u2]);
        await Assert.That(labels!.SequenceEqual(["DuplicateGrouper.Id", "SemanticStage.Id"])).IsTrue();
    }

    [Test]
    public async Task Text_ListsAllBlockingSubgroups()
    {
        ExtractedUnit V(string sym, Hash128 raw, Hash128 shape)
        {
            var u = TestUnits.FromTokens(sym, S1) with
            {
                RawTokenHash = raw, ShapeHash = shape, ShapeHashP = TestUnits.H("sp"),
            };
            return u with { Info = u.Info with { SymbolKey = sym, Name = sym } };
        }
        var a = V("A", TestUnits.H("r1"), TestUnits.H("s1"));
        var b = V("B", TestUnits.H("r1"), TestUnits.H("s1"));
        var c = V("C", TestUnits.H("r2"), TestUnits.H("s2"));
        var d = V("D", TestUnits.H("r2"), TestUnits.H("s2"));
        string empty = await BaselineAsync();
        var current = DuplicateGrouper.Group([a, b, c, d], TestsMode.Separate);
        var compared = FamilyComparison.Compare(empty, Recommendations.Rank(current));
        var f = compared.Single();
        await Assert.That(f.BlocksNewCode).IsTrue();
        await Assert.That(f.ExactSubgroups!.Count(s => s.Blocks)).IsEqualTo(2);

        var result = new ScanResult(compared, 4, 4, 1, TimeSpan.FromSeconds(1), false, "msbuild", [], []);
        await new TextReportWriter().WriteAsync(result, _dir, CancellationToken.None);
        string text = await File.ReadAllTextAsync(Path.Combine(_dir, "duplens-report.txt"));
        await Assert.That(text).Contains("Exact subgroups that fail the build:");
        await Assert.That(text).Contains("A, B");
        await Assert.That(text).Contains("C, D");
    }

    public void Dispose()
    {
        GC.SuppressFinalize(this);
        try { Directory.Delete(_dir, recursive: true); } catch { /* best effort */ }
    }
}
