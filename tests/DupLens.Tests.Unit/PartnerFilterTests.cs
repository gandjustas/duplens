using System.Collections.Immutable;
using DupLens.Core;
using DupLens.Embeddings;

namespace DupLens.Tests.Unit;

/// <summary>Vectors are requested only for methods that some other one matches in everything but cosine.</summary>
public sealed class PartnerFilterTests
{
    private static ExtractedUnit Sample(string name, IEnumerable<int> bag, IEnumerable<int> api, string? file = null) =>
        TestUnits.FromTokens(name, TestUnits.Stream(80, 1), api: [.. api.Select(a => "m" + a)], file: file) with
        {
            SubtreeBag = [.. bag.Select(b => TestUnits.H("s" + b))], CanonicalText = name, CanonicalHash = TestUnits.H(name),
        };

    /// <summary>Random sets whose similarity often lands on or next to the gates.</summary>
    private static List<ExtractedUnit> Samples(int seed)
    {
        var random = new Random(seed);
        return [.. Enumerable.Range(0, 160).Select(i =>
        {
            int cluster = random.Next(25) * 12;
            // Repeated elements are part of the multiset.
            var bag = Enumerable.Range(0, random.Next(0, 22)).Select(_ => cluster + random.Next(9)).Concat(Enumerable.Repeat(1000, random.Next(4)));
            var api = Enumerable.Range(0, 10).Where(_ => random.Next(3) > 0).Select(a => cluster + a);
            var unit = Sample("M" + i, bag, random.Next(12) == 0 ? [] : api, random.Next(6) == 0 ? "/shared.cs" : null);
            return random.Next(10) == 0 ? unit with { WalkSig = TestUnits.H("walk" + random.Next(4)) } : unit;
        })];
    }

    [Test]
    [Arguments("strict")]
    [Arguments("default")]
    [Arguments("lenient")]
    public async Task FindsExactlyTheMethodsWithAPossiblePartner(string name)
    {
        var profile = DetectionProfile.ByName(name)!;
        int partnered = 0, alone = 0;
        for (int seed = 0; seed < 12; seed++)
        {
            var units = Samples(seed);
            bool Pair(ExtractedUnit a, ExtractedUnit b)
            {
                if (a.WalkSig != default && a.WalkSig == b.WalkSig) return true;
                if (PairVerifier.OverlapsInSameFile(a, b)) return false;
                var e = PairVerifier.ComputeEvidence(a, b, profile);
                return SemanticMatcher.PassesT4Gate(1, e, profile) && (e.ApiJaccard > 0 || a.ApiSet.IsEmpty || b.ApiSet.IsEmpty);
            }
            var expected = units.Select(a => units.Any(b => !ReferenceEquals(a, b) && Pair(a, b))).ToArray();
            await Assert.That(PartnerFilter.Find(units, profile, CancellationToken.None)).IsEquivalentTo(expected, TUnit.Assertions.Enums.CollectionOrdering.Matching);
            partnered += expected.Count(e => e);
            alone += expected.Count(e => !e);
        }
        await Assert.That(partnered).IsGreaterThan(50);
        await Assert.That(alone).IsGreaterThan(50);
    }

    [Test]
    public async Task ZeroGate_KeepsEveryMethod()
    {
        var found = PartnerFilter.Find([Sample("A", [1], [1]), Sample("B", [2], [2])], DetectionProfile.Default with { T4StructGate = 0 }, CancellationToken.None);
        await Assert.That(found.All(f => f)).IsTrue();
    }

    [Test]
    public async Task Stage_AsksTheModelOnlyAboutPartneredMethods()
    {
        string db = Path.Combine(Path.GetTempPath(), "duplens-partners-" + Guid.NewGuid().ToString("N") + ".db");
        try
        {
            using var cache = new VectorCache(db);
            // The fake model knows no other texts and fails on them.
            var stage = new SemanticStage(new FakeEmbedder(new() { ["A"] = [1, 0], ["B"] = [1, 0] }), cache);
            var batch = new UnitBatch([Sample("A", [1, 2, 3], [1, 2]), Sample("B", [1, 2, 3], [1, 2]), Sample("C", [7, 8, 9], [1, 2]), Sample("D", [1, 2, 3], [5])],
                4, 1, "", false, ImmutableArray<string>.Empty, []);
            var result = await stage.AnalyzeAsync(batch, [], new ScanOptions(".", Semantic: true), CancellationToken.None);
            await Assert.That(result.Status).IsEqualTo(SemanticStatus.Completed);
            await Assert.That(result.Families.Single(f => f.Kind == CloneKind.SemanticT4).Members.Select(m => m.Info.Name)).IsEquivalentTo(["A", "B"]);
            var d = result.Diagnostics!;
            await Assert.That((d.PairsConsidered, d.NoPartner, d.NoVector, d.Accepted)).IsEqualTo((6L, 5L, 0L, 1));
        }
        finally
        {
            try { File.Delete(db); } catch (IOException) { /* best effort */ }
        }
    }
}
