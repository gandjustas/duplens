using DupLens.Core;

namespace DupLens.Tests.Unit;

public class GrouperTests
{
    private static ExtractedUnit U(string name, ulong raw, ulong shape, ulong shapeP,
        string project = "P1", bool test = false, int tokens = 40) =>
        new(new UnitInfo($"/src/{name}.cs", project, "net10.0", $"M:{name}", UnitKind.Method,
                "Owner", name, 0, 100, 1, 10, tokens, 6, test),
            new Hash128(0, raw), new Hash128(0, shape), new Hash128(0, shapeP));

    [Test]
    public async Task ExactCopies_FormT1Family()
    {
        var families = DuplicateGrouper.Group([U("a", 1, 10, 100), U("b", 1, 10, 100)], TestsMode.Separate);
        var f = families.Single();
        await Assert.That(f.Kind).IsEqualTo(CloneKind.ExactT1);
        await Assert.That(f.Members.Count).IsEqualTo(2);
    }

    [Test]
    public async Task RenamedCopies_FormT2Family()
    {
        var families = DuplicateGrouper.Group([U("a", 1, 10, 100), U("b", 2, 10, 100)], TestsMode.Separate);
        await Assert.That(families.Single().Kind).IsEqualTo(CloneKind.RenamedT2);
    }

    [Test]
    public async Task LiteralVariants_FormT2pFamily()
    {
        var families = DuplicateGrouper.Group([U("a", 1, 10, 100), U("b", 2, 11, 100)], TestsMode.Separate);
        await Assert.That(families.Single().Kind).IsEqualTo(CloneKind.ParametricT2P);
    }

    [Test]
    public async Task MixedGroup_ReportsStrongestPairKind_WithPerPairEdges()
    {
        var families = DuplicateGrouper.Group(
            [U("a", 1, 10, 100), U("b", 1, 10, 100), U("c", 2, 10, 100)], TestsMode.Separate);
        var f = families.Single();
        // Per-pair kinds (review-48a3ede): a↔b is exact, a↔c / b↔c renamed; family = strongest.
        await Assert.That(f.Kind).IsEqualTo(CloneKind.ExactT1);
        await Assert.That(f.Members.Count).IsEqualTo(3);
        await Assert.That(f.Edges!.Count).IsEqualTo(3);
        await Assert.That(f.Edges).HasSingleItem(e => e.Kind == CloneKind.ExactT1);
        await Assert.That(f.Edges.Count(e => e.Kind == CloneKind.RenamedT2)).IsEqualTo(2);
    }

    [Test]
    public async Task FamilyKind_IndependentOfMemberOrder()
    {
        // review-f57d2a0: a/b are renamed copies (same shape, different raw), c differs in
        // literals. The strongest pair (a↔b = T2) must define the kind in ANY order —
        // star-only unions made it depend on who came first.
        var a = U("a", 1, 10, 100);
        var b = U("b", 2, 10, 100);
        var c = U("c", 3, 20, 100);
        foreach (var order in new[] { new[] { a, b, c }, new[] { c, a, b }, new[] { b, c, a } })
        {
            var f = DuplicateGrouper.Group(order, TestsMode.Separate).Single();
            await Assert.That(f.Kind).IsEqualTo(CloneKind.RenamedT2);
            await Assert.That(f.Edges!).HasSingleItem(e => e.Kind == CloneKind.RenamedT2);
            await Assert.That(f.Edges!.Count(e => e.Kind == CloneKind.ParametricT2P)).IsEqualTo(2);
        }
    }

    [Test]
    public async Task Singletons_ProduceNoFamilies()
    {
        var families = DuplicateGrouper.Group([U("a", 1, 10, 100), U("b", 2, 20, 200)], TestsMode.Separate);
        await Assert.That(families).IsEmpty();
    }

    [Test]
    public async Task TestsSeparate_DoesNotMixScopes()
    {
        var families = DuplicateGrouper.Group(
            [U("a", 1, 10, 100), U("b", 1, 10, 100, test: true)], TestsMode.Separate);
        await Assert.That(families).IsEmpty(); // one main + one test, neither has a partner in its scope
    }

    [Test]
    public async Task TestsInclude_MixesScopes()
    {
        var families = DuplicateGrouper.Group(
            [U("a", 1, 10, 100), U("b", 1, 10, 100, test: true)], TestsMode.Include);
        await Assert.That(families).HasSingleItem();
    }

    [Test]
    public async Task CrossProject_RanksHigher()
    {
        var same = DuplicateGrouper.Group([U("a", 1, 10, 100), U("b", 1, 10, 100)], TestsMode.Separate);
        var cross = DuplicateGrouper.Group(
            [U("a", 1, 10, 100), U("b", 1, 10, 100, project: "P2")], TestsMode.Separate);
        await Assert.That(cross[0].Priority > same[0].Priority).IsTrue();
    }

    private static readonly string[] Base = TestUnits.Stream(100, 1);

    [Test]
    public async Task GappedPair_FormsT3Family_WithEvidenceAndFragments()
    {
        var b = Base.Take(50).Concat(new[] { "zz", "yy" }).Concat(Base.Skip(50)).ToArray();
        var families = DuplicateGrouper.Group(
            [TestUnits.FromTokens("a", Base), TestUnits.FromTokens("b", b)], TestsMode.Separate);
        var f = families.Single();
        await Assert.That(f.Kind).IsEqualTo(CloneKind.GappedT3);
        await Assert.That(f.Evidence).IsNotNull();
        await Assert.That(f.Fragments!).IsNotEmpty();
    }

    [Test]
    public async Task SameShape_DifferentContent_LowApi_IsShapeOnly_NotT2()
    {
        var a = TestUnits.FromTokens("a", Base, TestUnits.H("c1"), ["type:X"])
            with { ShapeHash = TestUnits.H("s"), ShapeHashP = TestUnits.H("sp") };
        var b = TestUnits.FromTokens("b", Base, TestUnits.H("c2"), ["type:Y"])
            with { ShapeHash = TestUnits.H("s"), ShapeHashP = TestUnits.H("sp") };
        var f = DuplicateGrouper.Group([a, b], TestsMode.Separate).Single();
        await Assert.That(f.Kind).IsEqualTo(CloneKind.ShapeOnly);
    }

    [Test]
    public async Task SameShape_DifferentContent_HighApi_IsT3()
    {
        var api = new[] { "type:X", "type:Y", "call:Shared" };
        var a = TestUnits.FromTokens("a", Base, TestUnits.H("c1"), api)
            with { ShapeHash = TestUnits.H("s"), ShapeHashP = TestUnits.H("sp") };
        var b = TestUnits.FromTokens("b", Base, TestUnits.H("c2"), api)
            with { ShapeHash = TestUnits.H("s"), ShapeHashP = TestUnits.H("sp") };
        var f = DuplicateGrouper.Group([a, b], TestsMode.Separate).Single();
        await Assert.That(f.Kind).IsEqualTo(CloneKind.GappedT3);
    }

    [Test]
    public async Task ExactFamily_PlusT3Bridge_KeepsStrongestKind()
    {
        var content = TestUnits.H("content");
        var a = TestUnits.FromTokens("a", Base, content) with { ShapeHash = TestUnits.H("s"), ShapeHashP = TestUnits.H("sp") };
        var b = TestUnits.FromTokens("b", Base, content) with { ShapeHash = TestUnits.H("s"), ShapeHashP = TestUnits.H("sp") };
        var gapped = Base.Take(50).Concat(new[] { "zz" }).Concat(Base.Skip(50)).ToArray();
        var c = TestUnits.FromTokens("c", gapped, content);
        var f = DuplicateGrouper.Group([a, b, c], TestsMode.Separate).Single();
        await Assert.That(f.Kind).IsEqualTo(CloneKind.RenamedT2);
        await Assert.That(f.Members.Count).IsEqualTo(3);
    }

    [Test]
    public async Task MergeDivergent_DedupsByFingerprint_KeepingCosAndMaxPriority()
    {
        // review-aa50321: T3 and T4 report the same divergent pair — merge, keep richest evidence.
        var a = TestUnits.FromTokens("a", Base);
        var b = TestUnits.FromTokens("b", Base);
        var fp = DuplicateGrouper.FamilyFingerprint(new List<ExtractedUnit> { a, b });
        var evT3 = new CloneEvidence(0.8, 0.9, 0.9, 0.5, 0.8);
        var evT4 = evT3 with { Cos = 0.95, Score = 0.9 };
        // T3 edge (a,b), T4 edge reversed (b,a) — same undirected pair (review-6da5e2d).
        var t3 = new CloneFamily(CloneKind.BehaviorDivergent, new[] { a, b }, 2.0, "t3", false, evT3, null, fp,
            Edges: [new CloneEdge("a", "b", CloneKind.BehaviorDivergent, evT3)]);
        var t4 = new CloneFamily(CloneKind.BehaviorDivergent, new[] { a, b }, 3.0, "t4", false, evT4, null, fp,
            Edges: [new CloneEdge("b", "a", CloneKind.BehaviorDivergent, evT4)]);
        var logical = new CloneFamily(CloneKind.ExactT1, new[] { a, b }, 5.0, "ok", false);

        var merged = DuplicateGrouper.MergeDivergent(new[] { t3, logical, t4 });

        await Assert.That(merged.Count).IsEqualTo(2);
        var d = merged.Single(f => f.Kind == CloneKind.BehaviorDivergent);
        await Assert.That(d.Priority).IsEqualTo(3.0);
        await Assert.That(d.Evidence!.Cos).IsEqualTo(0.95);
        await Assert.That(d.Edges!).HasSingleItem();                       // reverse edges collapsed into one
        await Assert.That(d.Edges![0].Evidence!.Cos).IsEqualTo(0.95); // kept the cos-bearing evidence
        await Assert.That(merged).Contains(f => f.Kind == CloneKind.ExactT1);
    }
}
