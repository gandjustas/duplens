using System.Text.Json;
using DupLens.Core;
using DupLens.Embeddings;

namespace DupLens.Tests.Unit;

/// <summary>Every exact candidate search returns what the reference comparison of all pairs returns.</summary>
public sealed class CandidateSearchTests
{
    [Test]
    public async Task Reference_ReturnsOrderedPairsAndSkipsMissingVectors()
    {
        float[]?[] vectors = [[1, 0], null, [0, 1], [1, 0], [1, 0.1f]];
        var pairs = new ReferenceSearch().Find(vectors, 0.9, CancellationToken.None);
        await Assert.That(pairs.Select(p => (p.A, p.B)).SequenceEqual([(0, 3), (0, 4), (3, 4)])).IsTrue();
        await Assert.That(pairs[0].Cos).IsEqualTo(1.0);
        await Assert.That(pairs[1].Cos).IsEqualTo(SemanticMatcher.Cosine(vectors[0]!, vectors[4]!));
    }

    /// <summary>Random clustered vectors around the threshold, sizes around the block and SIMD borders.</summary>
    [Test]
    [Arguments(1, 256, 0.85)]
    [Arguments(5, 7, 0.85)]
    [Arguments(131, 256, 0.80)]
    [Arguments(300, 100, 0.93)]
    [Arguments(257, 1024, 0.5)]
    [Arguments(40, 16, 0)]
    public async Task Blocked_MatchesReference(int count, int length, double minCos)
    {
        var random = new Random(count * 1000 + length);
        var centers = Enumerable.Range(0, 6).Select(_ => Vector(null)).ToArray();
        float[] Vector(float[]? near) => Enumerable.Range(0, length)
            .Select(i => (near?[i] ?? 0) + (float)((random.NextDouble() - 0.5) * (near is null ? 2 : random.NextDouble()))).ToArray();
        var vectors = Enumerable.Range(0, count).Select(i => i % 17 == 5 ? null : i % 23 == 7 ? new float[length] :
            i % 2 == 0 ? SemanticMatcher.Normalize(Vector(centers[i % 6])) : Vector(centers[i % 6])).ToArray();
        if (count > 10) vectors[3] = new float[length + 1]; // another model size has no cosine with the rest
        var expected = new ReferenceSearch().Find(vectors, minCos, CancellationToken.None);
        var actual = new BlockedSearch().Find(vectors, minCos, CancellationToken.None);
        await Assert.That(actual.SequenceEqual(expected)).IsTrue();
        await Assert.That(new BlockedSearch(1).Find(vectors, minCos, CancellationToken.None).SequenceEqual(expected)).IsTrue();
        if (count > 100) await Assert.That(expected.Count).IsGreaterThan(0);
    }

    [Test]
    public async Task Blocked_KeepsPairsExactlyAtTheThreshold()
    {
        var random = new Random(1);
        var vectors = Enumerable.Range(0, 60).Select(_ => (float[]?)SemanticMatcher.Normalize(
            Enumerable.Range(0, 256).Select(_ => (float)random.NextDouble()).ToArray())).ToArray();
        foreach (var pair in new ReferenceSearch().Find(vectors, 0.7, CancellationToken.None).Take(200))
            await Assert.That(new BlockedSearch(1).Find(vectors, pair.Cos, CancellationToken.None)).Contains(pair);
    }

    [Test]
    public async Task Blocked_StopsOnCancellation()
    {
        using var cancelled = new CancellationTokenSource();
        await cancelled.CancelAsync();
        await Assert.That(() => new BlockedSearch().Find([[1, 0], [1, 0]], 0.9, cancelled.Token)).Throws<OperationCanceledException>();
    }

    /// <summary>The same walk is a stronger proof than vectors: a far pair is found, unless its APIs are disjoint.</summary>
    [Test]
    [Arguments("sum", "sum", "member:global::App.Order.Total", "member:global::App.Order.Total", 1)]
    [Arguments("sum", "sum", "call:global::System.Linq.Enumerable.Sum", "call:string.Trim()", 1)]
    [Arguments("sum", "sum", "call:global::System.Linq.Enumerable.Sum", "member:global::App.Order.Total", 1)]
    [Arguments("sum", "sum", "member:global::App.Order.Total", "member:global::App.Invoice.Total", 0)]
    [Arguments("sum", "sum", "type:int", "type:int", 1)]
    [Arguments("sum", "sum", "type:global::System.Collections.Generic.List<global::App.Order>", "type:global::System.Collections.Generic.List<global::App.Invoice>", 0)]
    [Arguments("sum", "product", "member:global::App.Order.Total", "member:global::App.Order.Total", 0)]
    [Arguments("", "", "member:global::App.Order.Total", "member:global::App.Order.Total", 0)]
    public async Task SameWalk_IsAcceptedWithoutSimilarVectors(string first, string second, string firstApi, string secondApi, int expected)
    {
        ExtractedUnit Sample(string name, int seed, string walk, string api) => TestUnits.FromTokens(name, TestUnits.Stream(80, seed), file: $"/{name}.cs", api: [api]) with
        {
            CanonicalText = name, CanonicalHash = TestUnits.H(name), WalkSig = walk.Length > 0 ? TestUnits.H(walk) : default,
        };
        string db = Path.Combine(Path.GetTempPath(), "duplens-search-" + Guid.NewGuid().ToString("N") + ".db");
        try
        {
            using var cache = new VectorCache(db);
            var stage = new SemanticStage(new FakeEmbedder(new() { ["A"] = [1, 0], ["B"] = [0, 1] }), cache);
            var result = await stage.AnalyzeAsync(new UnitBatch([Sample("A", 1, first, firstApi), Sample("B", 50, second, secondApi)], 2, 1, "", false, [], []), [],
                new ScanOptions(".", Semantic: true), CancellationToken.None);
            await Assert.That(result.Families.Count(f => f.Kind == CloneKind.SemanticT4)).IsEqualTo(expected);
            await Assert.That(result.Diagnostics!.Accepted + result.Diagnostics.BelowCosCandidate + result.Diagnostics.ApiDisjoint).IsEqualTo(1);
        }
        finally
        {
            try { File.Delete(db); } catch (IOException) { /* best effort */ }
        }
    }

    /// <summary>Pairs, groups and therefore CI decisions do not depend on the implementation.</summary>
    [Test]
    [Arguments("strict")]
    [Arguments("lenient")]
    public async Task Blocked_GivesTheSameFamiliesAsReference(string profile)
    {
        var random = new Random(7);
        var map = new Dictionary<string, float[]>(StringComparer.Ordinal);
        var units = new List<ExtractedUnit>();
        for (int i = 0; i < 90; i++)
        {
            string name = "M" + i;
            int cluster = i % 9;
            map[name] = SemanticMatcher.Normalize(Enumerable.Range(0, 64)
                .Select(d => (d % 9 == cluster ? 1f : 0f) + (float)random.NextDouble() * 0.45f).ToArray());
            string[] tokens = TestUnits.Stream(80, cluster);
            tokens[i % 80] = "x" + i;
            units.Add(TestUnits.FromTokens(name, tokens, file: $"/{i}.cs") with { CanonicalText = name, CanonicalHash = TestUnits.H(name) });
        }
        string db = Path.Combine(Path.GetTempPath(), "duplens-search-" + Guid.NewGuid().ToString("N") + ".db");
        try
        {
            using var cache = new VectorCache(db);
            async Task<SemanticResult> RunAsync(ICandidateSearch search) => await new SemanticStage(new FakeEmbedder(map), cache, search)
                .AnalyzeAsync(new UnitBatch(units, 90, 1, "", false, [], []), [],
                    new ScanOptions(".", Semantic: true, Dims: 64, Profile: DetectionProfile.ByName(profile)), CancellationToken.None);
            var expected = await RunAsync(new ReferenceSearch());
            var actual = await RunAsync(new BlockedSearch());
            await Assert.That(expected.Families).IsNotEmpty();
            await Assert.That(JsonSerializer.Serialize(actual)).IsEqualTo(JsonSerializer.Serialize(expected));
        }
        finally
        {
            try { File.Delete(db); } catch (IOException) { /* best effort */ }
        }
    }

    [Test]
    public async Task Diagnostics_CountMissingVectorsAndOverlappingMethods()
    {
        // B is a local function of A, so they are not compared. Pairs left: A–C, A–D, B–C, B–D, C–D.
        ExtractedUnit Sample(string name, string file, int start, int end)
        {
            var u = TestUnits.FromTokens(name, TestUnits.Stream(80, 1), file: file);
            return u with { Info = u.Info with { StartOffset = start, EndOffset = end }, CanonicalText = name, CanonicalHash = TestUnits.H(name) };
        }
        string db = Path.Combine(Path.GetTempPath(), "duplens-search-" + Guid.NewGuid().ToString("N") + ".db");
        try
        {
            using var cache = new VectorCache(db);
            var stage = new SemanticStage(new FakeEmbedder(new() { ["A"] = [1, 0], ["B"] = [1, 0], ["C"] = [0, 1], ["D"] = [1, 0] }), cache);
            var batch = new UnitBatch([Sample("A", "/a.cs", 0, 100), Sample("B", "/a.cs", 10, 50), Sample("C", "/c.cs", 0, 100), Sample("D", "/d.cs", 0, 100)],
                3, 1, "", false, [], []);
            var result = await stage.AnalyzeAsync(batch, [], new ScanOptions(".", Semantic: true), CancellationToken.None);
            var d = result.Diagnostics!;
            await Assert.That((d.PairsConsidered, d.NoVector, d.BelowCosCandidate)).IsEqualTo((5L, 0L, 3L));
            await Assert.That(d.PairsConsidered).IsEqualTo(d.NoVector + d.BelowCosCandidate + d.ApiDisjoint + d.GateCos + d.GateStructOrApi + d.GateMinStruct + d.BehaviorDivergent + d.Accepted);
        }
        finally
        {
            try { File.Delete(db); } catch (IOException) { /* best effort */ }
        }
    }
}
