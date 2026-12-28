using System.Collections.Immutable;
using DupLens.Core;
using DupLens.Embeddings;
using DupLens.Roslyn;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace DupLens.Tests.Unit;

public sealed class SemanticTests : IDisposable
{
    private readonly string _db = Path.Combine(Path.GetTempPath(), "duplens-vec-" + Guid.NewGuid().ToString("N") + ".db");

    [Test]
    public async Task Cosine_IdenticalAndOrthogonal()
    {
        await Assert.That(Math.Round(SemanticMatcher.Cosine(new float[] { 1, 0, 0 }, new float[] { 1, 0, 0 }), 5)).IsEqualTo(1.0);
        await Assert.That(Math.Round(SemanticMatcher.Cosine(new float[] { 1, 0, 0 }, new float[] { 0, 1, 0 }), 5)).IsEqualTo(0.0);
    }

    [Test]
    public async Task Normalize_UnitNorm()
    {
        var v = SemanticMatcher.Normalize(new float[] { 3, 4 });
        await Assert.That(Math.Round(Math.Sqrt(v[0] * v[0] + v[1] * v[1]), 5)).IsEqualTo(1.0);
    }

    [Test]
    public async Task T4Gate_RequiresCosAndStructOrApi()
    {
        var highStruct = new CloneEvidence(0.7, 0.5, 0.5, 0.2, 0.5);
        var lowBoth = new CloneEvidence(0.3, 0.5, 0.5, 0.2, 0.3);
        var highApi = new CloneEvidence(0.3, 0.5, 0.5, 0.8, 0.4);
        var inverseOps = new CloneEvidence(0.06, 0.6, 0.47, 1.0, 0.5); // ToBytes/FromBytes: high cos+API, ~zero structure
        await Assert.That(SemanticMatcher.PassesT4Gate(0.95, highStruct)).IsTrue();
        await Assert.That(SemanticMatcher.PassesT4Gate(0.95, highApi)).IsTrue();
        await Assert.That(SemanticMatcher.PassesT4Gate(0.95, lowBoth)).IsFalse();   // cos alone is not enough
        await Assert.That(SemanticMatcher.PassesT4Gate(0.80, highStruct)).IsFalse(); // cos below gate
        await Assert.That(SemanticMatcher.PassesT4Gate(0.956, inverseOps)).IsFalse(); // Struct floor rejects inverse ops
    }

    private static (string Text, Hash128 Hash) Render(string source, string methodName)
    {
        var (model, node) = TestCompilation.Method(source, methodName);
        var sym = (IMethodSymbol)model.GetDeclaredSymbol(node)!;
        var norm = ShapeNormalizer.Normalize(node, model);
        var (_, api, _) = ContentAnalyzer.Analyze(node, model);
        return CanonicalRenderer.Render(sym, norm.Tokens, api);
    }

    [Test]
    public async Task Canonical_RenamedClones_SameHash()
    {
        const string src = """
            class A { public decimal Sum(decimal[] xs) { decimal t = 0m; foreach (var x in xs) { t += x; } return System.Math.Round(t, 2); } }
            class B { public decimal Add(decimal[] vals) { decimal acc = 0m; foreach (var v in vals) { acc += v; } return System.Math.Round(acc, 2); } }
            """;
        await Assert.That(Render(src, "Add").Hash).IsEqualTo(Render(src, "Sum").Hash);
    }

    [Test]
    public async Task Canonical_DifferentSemantics_DifferentHash()
    {
        const string src = """
            class A { public decimal F(decimal x) { return x * 2m; } public double G(double x) { return x * 2d; } }
            """;
        await Assert.That(Render(src, "G").Hash).IsNotEqualTo(Render(src, "F").Hash);
    }

    [Test]
    public async Task VectorCache_Roundtrips()
    {
        using var cache = new VectorCache(_db);
        cache.Put("hash1", "model:v1", new float[] { 0.5f, 0.5f });
        var got = cache.TryGet("hash1", "model:v1");
        await Assert.That(got).IsNotNull();
        await Assert.That(got![0]).IsEqualTo(0.5f);
        await Assert.That(cache.TryGet("hash1", "model:v2")).IsNull(); // model change invalidates
    }

    [Test]
    public async Task SemanticStage_FormsT4Family_WithFakeEmbedder()
    {
        var s1 = TestUnits.Stream(80, 1);
        var s2 = s1.Take(40).Concat(new[] { "zz" }).Concat(s1.Skip(40)).ToArray();
        var a = TestUnits.FromTokens("a", s1) with { CanonicalText = "ca", CanonicalHash = TestUnits.H("ca") };
        var b = TestUnits.FromTokens("b", s2) with { CanonicalText = "cb", CanonicalHash = TestUnits.H("cb") };
        var fake = new FakeEmbedder(new() { ["ca"] = new float[] { 1, 0, 0 }, ["cb"] = new float[] { 1, 0, 0 } });
        using var vc = new VectorCache(_db);
        var stage = new SemanticStage(fake, vc);
        var opts = new ScanOptions("/x", Semantic: true);

        var result = await stage.AugmentAsync(new[] { a, b }, Array.Empty<CloneFamily>(), opts, CancellationToken.None);
        await Assert.That(result).Contains(f => f.Kind == CloneKind.SemanticT4 && f.Members.Count == 2);
    }

    [Test]
    public async Task SemanticStage_Triangle_RecordsAllThreePairs()
    {
        // review-f57d2a0: the third pair of a T4 triangle was skipped once its ends were
        // already unioned — the graph lost the strongest edge. Verification ≠ merging.
        var s1 = TestUnits.Stream(80, 1);
        ExtractedUnit V(string name, string[] tokens) => TestUnits.FromTokens(name, tokens) with
        {
            CanonicalText = name, CanonicalHash = TestUnits.H(name)
        };
        var a = V("a", s1);
        var b = V("b", s1.Take(40).Concat(new[] { "zz" }).Concat(s1.Skip(40)).ToArray());
        var c = V("c", s1.Take(60).Concat(new[] { "qq" }).Concat(s1.Skip(60)).ToArray());
        var fake = new FakeEmbedder(new() { ["a"] = new float[] { 1, 0 }, ["b"] = new float[] { 1, 0 }, ["c"] = new float[] { 1, 0 } });
        using var vc = new VectorCache(_db);
        var stage = new SemanticStage(fake, vc);
        var result = await stage.AugmentAsync(new[] { a, b, c }, Array.Empty<CloneFamily>(),
            new ScanOptions("/x", Semantic: true), CancellationToken.None);
        var f = result.Single(f => f.Kind == CloneKind.SemanticT4);
        await Assert.That(f.Members.Count).IsEqualTo(3);
        await Assert.That(f.Edges!.Count).IsEqualTo(3);
    }

    [Test]
    public async Task SemanticStage_GracefulWhenOllamaUnavailable()
    {
        using var emb = new OllamaEmbedder("http://localhost:1", "m", 256, TimeSpan.FromMilliseconds(300));
        using var vc = new VectorCache(_db);
        var stage = new SemanticStage(emb, vc);
        var families = new[] { new CloneFamily(CloneKind.ExactT1, new[] { TestUnits.FromTokens("a", TestUnits.Stream(40, 1)) }, 1, "h", false) };
        var opts = new ScanOptions("/x", Semantic: true);

        var result = await stage.AugmentAsync(Array.Empty<ExtractedUnit>(), families, opts, CancellationToken.None);
        await Assert.That(ReferenceEquals(families, result)).IsTrue();
        var outcome = await stage.AnalyzeAsync(new UnitBatch([], 0, 0, "", false, [], []), families, opts, CancellationToken.None);
        await Assert.That(outcome.Status).IsEqualTo(SemanticStatus.Skipped);
        await Assert.That(outcome.Warning).Contains("Ollama");
        await Assert.That(ReferenceEquals(families, outcome.Families)).IsTrue();
    }

    [Test]
    [Arguments(TestsMode.Exclude, 1)]
    [Arguments(TestsMode.Separate, 2)]
    [Arguments(TestsMode.Include, 1)]
    public async Task ScopeAndGraphAreRespected(TestsMode mode, int expected)
    {
        var map = new Dictionary<string, float[]>();
        var units = new List<ExtractedUnit>();
        foreach (string name in new[] { "TestA", "TestB", "A", "B" })
        {
            bool test = name.StartsWith('T');
            var u = TestUnits.FromTokens(name, TestUnits.Stream(80, 1), project: name.EndsWith('A') ? "Core" : "Reporting");
            units.Add(u with { Info = u.Info with { IsTest = test, OwnerType = name },
                CanonicalText = name, CanonicalHash = TestUnits.H(name) });
            if (!test || mode != TestsMode.Exclude) map[name] = [1, 0];
        }
        using var cache = new VectorCache(_db);
        var batch = new UnitBatch(units, 4, 2, "", false, [], [],
            new Dictionary<string, IReadOnlyList<string>> { ["Reporting"] = ["Core"] });
        var stage = new SemanticStage(new FakeEmbedder(map), cache);
        foreach (var order in new[] { units, units.AsEnumerable().Reverse().ToList() })
        {
            var families = await stage.AugmentAsync(batch with { Units = order }, [], new ScanOptions(".", Tests: mode), CancellationToken.None);
            await Assert.That(families.Count).IsEqualTo(expected);
            foreach (var f in families)
            {
                await Assert.That(f.IsMixed).IsEqualTo(mode == TestsMode.Include);
                await Assert.That(f.RefactorLocation).Contains("in Core");
                await Assert.That(f.Members.Count).IsEqualTo(mode == TestsMode.Include ? 4 : 2);
            }
        }
    }

    [Test]
    public async Task RankPrefersSubstantialCopiesOverSimilarCommands()
    {
        var a = TestUnits.FromTokens("a", TestUnits.Stream(80, 1));
        var b = a with { Info = a.Info with { Name = "b" } };
        var copy = new CloneFamily(CloneKind.ExactT1, [a, b], 1, "", false);
        var sql = new CloneFamily(CloneKind.GappedT3,
            [a with { Refs = [new("M:Db.ExecuteScalar", EdgeKind.Calls)] },
             b with { Refs = [new("M:Db.ExecuteNonQuery", EdgeKind.Calls)] }], 100, "", false);
        var ranked = Recommendations.Rank([sql, copy]);
        await Assert.That(ranked[0].Review).IsEqualTo(ReviewLevel.Extract);
        await Assert.That(ranked[1].Review).IsEqualTo(ReviewLevel.Inspect);
        await Assert.That(ranked[1].Hint).Contains("ExecuteNonQuery");
    }

    [Test]
    public async Task AllFindsAlternativeImplementationWithoutRepeatingExactPair()
    {
        var tokens = TestUnits.Stream(80, 1);
        var map = new Dictionary<string, float[]>();
        ExtractedUnit Sample(string name, string[] body, string api)
        {
            map[name] = [1, 0]; // Deliberately identical vectors, including the negative example.
            return TestUnits.FromTokens(name, body, api: [api]) with
            {
                CanonicalText = name, CanonicalHash = TestUnits.H(name)
            };
        }
        var a = Sample("A", tokens, "Read");
        var b = Sample("B", tokens, "Read") with
        {
            RawTokenHash = a.RawTokenHash, ShapeHash = a.ShapeHash, ShapeHashP = a.ShapeHashP
        };
        string[] variant = [.. tokens.Take(45), .. TestUnits.Stream(35, 42)];
        var c = Sample("C", variant, "Read");
        var d = Sample("D", [.. tokens.Skip(40), .. TestUnits.Stream(40, 71)], "Write");
        var exact = new CloneFamily(CloneKind.ExactT1, [a, b], 1, "", false);
        using var cache = new VectorCache(_db);
        var stage = new SemanticStage(new FakeEmbedder(map), cache);
        var options = new ScanOptions(".", Semantic: true);
        ExtractedUnit[] units = [a, b, c, d];
        var before = await stage.AugmentAsync(units, [exact], options, CancellationToken.None);
        await Assert.That(before).HasSingleItem();
        var after = await stage.AugmentAsync(units, [exact], options with { EmbedScope = EmbedScope.All }, CancellationToken.None);
        await Assert.That(after).Contains(exact);
        var semantic = after.Single(f => f.Kind == CloneKind.SemanticT4);
        await Assert.That(semantic.Members.Count).IsEqualTo(2);
        await Assert.That(semantic.Members).Contains(c);
        await Assert.That(semantic.Members).DoesNotContain(d);
        await Assert.That(semantic.Members).HasSingleItem(u => u == a || u == b);
    }

    /// <summary>T3 found the pair and put its methods into different families, so T4 must not join them again.</summary>
    [Test]
    public async Task PairSeparatedByT3_IsNotReportedAgain()
    {
        var map = new Dictionary<string, float[]>();
        ExtractedUnit Sample(string name, int gap)
        {
            map[name] = [1, 0];
            string[] tokens = TestUnits.Stream(80, 1);
            return TestUnits.FromTokens(name, [.. tokens.Take(gap), "x" + name, .. tokens.Skip(gap)], api: ["Read"]) with { CanonicalText = name, CanonicalHash = TestUnits.H(name) };
        }
        ExtractedUnit[] units = [Sample("A", 10), Sample("B", 30), Sample("C", 50), Sample("D", 70)];
        CloneFamily[] split = [new(CloneKind.GappedT3, [units[0], units[1]], 1, "", false), new(CloneKind.GappedT3, [units[2], units[3]], 1, "", false)];
        using var cache = new VectorCache(_db);
        var stage = new SemanticStage(new FakeEmbedder(map), cache);
        var options = new ScanOptions(".", Semantic: true, EmbedScope: EmbedScope.All);
        await Assert.That((await stage.AugmentAsync(units, split, options, CancellationToken.None)).Count(f => f.Kind == CloneKind.SemanticT4)).IsEqualTo(0);
        // Without the T3 families the same vectors do make a T4 family.
        await Assert.That((await stage.AugmentAsync(units, [], options, CancellationToken.None)).Count(f => f.Kind == CloneKind.SemanticT4)).IsEqualTo(1);
    }

    [Test]
    public async Task MemoryLimit_SkipsTheScopeWithoutEmbedding()
    {
        using var cache = new VectorCache(_db);
        var stage = new SemanticStage(new FakeEmbedder([]), cache, maxMemoryBytes: 1_000_000);
        var unit = TestUnits.FromTokens("A", TestUnits.Stream(50, 1)) with { CanonicalText = "A" };
        // Copies in different files: methods without a possible partner would need no memory.
        var batch = new UnitBatch(Enumerable.Range(0, 2001).Select(i => unit with { Info = unit.Info with { FilePath = $"/{i}.cs" } }).ToList(), 1, 1, "", false, [], []);
        var result = await stage.AnalyzeAsync(batch, [], new ScanOptions(".", Semantic: true), CancellationToken.None);
        await Assert.That(result.Status).IsEqualTo(SemanticStatus.Skipped);
        await Assert.That(result.Warning).Contains("memory");
        var scope = result.Scopes!.Single();
        await Assert.That((scope.Name, scope.Methods, scope.Candidates)).IsEqualTo(("production code", 2001, 2001));
        await Assert.That(scope.Skipped).Contains("memory");
    }

    /// <summary>More vectors than one batch: the first batch is saved, the second one never ends.</summary>
    [Test]
    public async Task TimeBudget_SkipsTheScopeAndTheNextRunContinues()
    {
        var units = Enumerable.Range(0, 40).Select(i => TestUnits.FromTokens("M" + i, TestUnits.Stream(80, i)) with
        {
            CanonicalText = "M" + i, CanonicalHash = TestUnits.H("M" + i),
        }).ToList();
        var batch = new UnitBatch(units, 1, 1, "", false, [], []);
        var options = new ScanOptions(".", Semantic: true, SemanticBudget: TimeSpan.FromMilliseconds(300));
        using var cache = new VectorCache(_db);
        var embedder = new StallingEmbedder { Batches = 1 };
        var stage = new SemanticStage(embedder, cache);

        var stopped = await stage.AnalyzeAsync(batch, [], options, CancellationToken.None);
        await Assert.That(stopped.Status).IsEqualTo(SemanticStatus.Skipped);
        await Assert.That(stopped.Warning).Contains("32 of 40");
        await Assert.That(stopped.Scopes!.Single().Skipped).Contains("budget");

        embedder.Batches = 1;
        var finished = await stage.AnalyzeAsync(batch, [], options with { SemanticBudget = null }, CancellationToken.None);
        await Assert.That(finished.Status).IsEqualTo(SemanticStatus.Completed);
        await Assert.That(embedder.Embedded).IsEqualTo(40);
    }

    [Test]
    public async Task UserCancellation_IsNotReportedAsAnExhaustedBudget()
    {
        using var cache = new VectorCache(_db);
        using var cancel = new CancellationTokenSource(100);
        var units = new[] { "A", "B" }.Select(n => TestUnits.FromTokens(n, TestUnits.Stream(80, 1)) with { CanonicalText = n, CanonicalHash = TestUnits.H(n) }).ToList();
        var stage = new SemanticStage(new StallingEmbedder(), cache);
        await Assert.That(() => stage.AnalyzeAsync(new UnitBatch(units, 1, 1, "", false, [], []), [],
            new ScanOptions(".", Semantic: true, SemanticBudget: TimeSpan.FromMinutes(1)), cancel.Token)).Throws<OperationCanceledException>();
    }

    [Test]
    public async Task VectorCache_WithoutAFile_LivesInMemory()
    {
        using (var cache = new VectorCache(null))
        {
            cache.Put("a", "m", [1, 2]);
            await Assert.That(cache.TryGet("a", "m")!.SequenceEqual([1f, 2f])).IsTrue();
        }
        using var next = new VectorCache(null);
        await Assert.That(next.TryGet("a", "m")).IsNull();
    }

    [Test]
    public async Task VectorCache_LoadsOnlyWhatIsAsked()
    {
        using var cache = new VectorCache(_db);
        cache.PutMany("m", Enumerable.Range(0, 1200).Select(i => ($"h{i}", new[] { (float)i })));
        cache.Put("h1", "other", [9f]);
        var some = cache.Load("m", [.. Enumerable.Range(100, 700).Select(i => $"h{i}"), "absent"]);
        await Assert.That(some.Count).IsEqualTo(700);
        await Assert.That(some["h777"][0]).IsEqualTo(777f);
        await Assert.That(cache.Load("m", ["h1"])["h1"][0]).IsEqualTo(1f);
        await Assert.That(cache.Load("m", [])).IsEmpty();
    }

    /// <summary>The found T1–T3 families must survive a broken vector cache.</summary>
    [Test]
    public async Task BrokenVectorCache_SkipsT4AndKeepsFamilies()
    {
        var units = new[] { "A", "B" }.Select(n => TestUnits.FromTokens(n, TestUnits.Stream(80, 1)) with { CanonicalText = n, CanonicalHash = TestUnits.H(n) }).ToList();
        var family = new CloneFamily(CloneKind.ExactT1, [TestUnits.FromTokens("C", TestUnits.Stream(80, 2)), TestUnits.FromTokens("D", TestUnits.Stream(80, 2))], 1, "", false);
        using var cache = new VectorCache(_db);
        await using (var other = new Microsoft.Data.Sqlite.SqliteConnection($"Data Source={_db}"))
        {
            await other.OpenAsync();
            await using var drop = other.CreateCommand();
            drop.CommandText = "DROP TABLE embeddings";
            await drop.ExecuteNonQueryAsync();
        }
        var stage = new SemanticStage(new FakeEmbedder(new() { ["A"] = [1f, 0f], ["B"] = [1f, 0f] }), cache);
        var result = await stage.AnalyzeAsync(new UnitBatch(units, 1, 1, "", false, [], []), [family], new ScanOptions(".", Semantic: true), CancellationToken.None);
        await Assert.That(result.Families.Single()).IsEqualTo(family);
        await Assert.That(result.Status).IsEqualTo(SemanticStatus.Skipped);
        await Assert.That(result.Warning).Contains("T4 failed");
    }

    /// <summary>A damaged record is a miss: the vector is computed again and the pair is still found.</summary>
    [Test]
    [Arguments("vec = x'0000C07F00000000' WHERE canonical_hash = @h")] // NaN, 0
    [Arguments("vec = x'0000000000000000' WHERE canonical_hash = @h")] // no direction to compare
    [Arguments("vec = x'000000' WHERE canonical_hash = @h")]
    [Arguments("vec = x'' WHERE canonical_hash = @h")]
    [Arguments("vec = 'invalid' WHERE canonical_hash = @h")]
    [Arguments("vec = 'eight ch' WHERE canonical_hash = @h")]
    [Arguments("dim = 'unknown' WHERE canonical_hash = @h")]
    [Arguments("dim = 2.5 WHERE canonical_hash = @h")]
    [Arguments("vec = x'0000803F' WHERE canonical_hash = @h")]          // shorter than dim says
    [Arguments("vec = x'0000803F', dim = 1 WHERE canonical_hash = @h")] // whole, but unlike the others
    [Arguments("vec = x'0000803F', dim = 1")]                           // none like the model's
    [Arguments("DELETE FROM embedding_models; UPDATE embeddings SET vec = x'0000803F', dim = 1")] // an index of the previous version
    [Arguments("vec = x'0000803F', dim = 1; UPDATE embedding_models SET dim = 'unknown'")]
    [Arguments("vec = x'0000803F', dim = 1; UPDATE embedding_models SET dim = 9223372036854775807")]
    [Arguments("vec = x'0000803F', dim = 1; UPDATE embedding_models SET dim = -1")]
    [Arguments("vec = x'0000803F', dim = 1; UPDATE embedding_models SET dim = 1", 3)]
    [Arguments("vec = x'0000803F', dim = 1", 3)]                        // the same, and one method is new
    public async Task DamagedVector_IsComputedAgain(string damage, int methods = 2)
    {
        string[] names = [.. new[] { "A", "B", "C" }.Take(methods)];
        var units = names.Select(n => TestUnits.FromTokens(n, TestUnits.Stream(80, 1)) with { CanonicalText = n, CanonicalHash = TestUnits.H(n) }).ToList();
        var embedder = new FakeEmbedder(names.ToDictionary(n => n, _ => new[] { 1f, 0f }));
        var options = new ScanOptions(".", Semantic: true);
        using var cache = new VectorCache(_db);
        Task<SemanticResult> RunAsync(int count) => new SemanticStage(embedder, cache).AnalyzeAsync(new UnitBatch(units.Take(count).ToList(), 1, 1, "", false, [], []), [], options, CancellationToken.None);
        await Assert.That((await RunAsync(2)).Families).HasSingleItem();
        await using (var other = new Microsoft.Data.Sqlite.SqliteConnection($"Data Source={_db}"))
        {
            await other.OpenAsync();
            await using var command = other.CreateCommand();
            command.CommandText = (damage.StartsWith("DELETE", StringComparison.Ordinal) ? "" : "UPDATE embeddings SET ") + damage;
            command.Parameters.AddWithValue("@h", TestUnits.H("A").ToHex());
            await Assert.That(await command.ExecuteNonQueryAsync()).IsGreaterThan(0);
        }
        for (int run = 0; run < 2; run++) // the second run reads the repaired records
        {
            var result = await RunAsync(names.Length);
            await Assert.That(result.Status).IsEqualTo(SemanticStatus.Completed);
            await Assert.That(result.Families.Single().Members.Count).IsEqualTo(names.Length);
        }
        await Assert.That(cache.TryGet(TestUnits.H("A").ToHex(), embedder.ModelId)!.SequenceEqual([1f, 0f])).IsTrue();
    }

    /// <summary>Such a vector is similar to nothing, so the search would complete and silently find no pairs.</summary>
    [Test]
    public async Task ZeroVectorFromTheModel_IsReported()
    {
        var units = new[] { "A", "B" }.Select(n => TestUnits.FromTokens(n, TestUnits.Stream(80, 1)) with { CanonicalText = n, CanonicalHash = TestUnits.H(n) }).ToList();
        using var cache = new VectorCache(_db);
        var stage = new SemanticStage(new FakeEmbedder(new() { ["A"] = [1f, 0f], ["B"] = [0f, 0f] }), cache);
        var result = await stage.AnalyzeAsync(new UnitBatch(units, 1, 1, "", false, [], []), [], new ScanOptions(".", Semantic: true), CancellationToken.None);
        await Assert.That(result.Status).IsEqualTo(SemanticStatus.Skipped);
        await Assert.That(result.Warning).Contains("zero vector");
    }

    /// <summary>A server that accepts connections and never answers must not hold the scan longer than the budget.</summary>
    [Test]
    public async Task Budget_CoversTheHealthCheck()
    {
        var silent = new System.Net.Sockets.TcpListener(System.Net.IPAddress.Loopback, 0);
        silent.Start();
        try
        {
            using var embedder = new OllamaEmbedder($"http://127.0.0.1:{((System.Net.IPEndPoint)silent.LocalEndpoint).Port}", "m", 8, TimeSpan.FromSeconds(20));
            using var cache = new VectorCache(_db);
            var watch = System.Diagnostics.Stopwatch.StartNew();
            var result = await new SemanticStage(embedder, cache).AnalyzeAsync(new UnitBatch([], 0, 0, "", false, [], []), [],
                new ScanOptions(".", Semantic: true, SemanticBudget: TimeSpan.FromMilliseconds(200)), CancellationToken.None);
            await Assert.That(result.Status).IsEqualTo(SemanticStatus.Skipped);
            await Assert.That(result.Warning).Contains("time budget");
            await Assert.That(watch.Elapsed).IsLessThan(TimeSpan.FromSeconds(10));
        }
        finally { silent.Stop(); }
    }

    /// <summary>Answers the given number of batches, then waits until it is cancelled.</summary>
    private sealed class StallingEmbedder : IEmbedder
    {
        public int Batches { get; set; }
        public int Embedded { get; private set; }
        public string ModelId => "stalling:v1";
        public async Task<float[]> EmbedAsync(string text, CancellationToken ct) => (await EmbedBatchAsync([text], ct))[0];

        public async Task<IReadOnlyList<float[]>> EmbedBatchAsync(IReadOnlyList<string> texts, CancellationToken ct)
        {
            if (Batches-- <= 0) await Task.Delay(Timeout.Infinite, ct);
            Embedded += texts.Count;
            return texts.Select((_, i) => new[] { 1f, i }).ToList();
        }
    }

    [Test]
    public async Task Coverage_CountsCandidatesPerScope()
    {
        ExtractedUnit Sample(string name, bool test, bool embeddable = true)
        {
            var u = TestUnits.FromTokens(name, TestUnits.Stream(80, name.Length));
            return u with { Info = u.Info with { IsTest = test }, CanonicalText = embeddable ? name : "", CanonicalHash = TestUnits.H(name) };
        }
        using var cache = new VectorCache(_db);
        var stage = new SemanticStage(new FakeEmbedder(new() { ["A"] = [1, 0], ["BB"] = [0, 1] }), cache);
        var batch = new UnitBatch([Sample("A", false), Sample("BB", false), Sample("CCC", false, embeddable: false), Sample("T", true)], 4, 1, "", false, [], []);
        var result = await stage.AnalyzeAsync(batch, [], new ScanOptions(".", Semantic: true), CancellationToken.None);
        await Assert.That(result.Status).IsEqualTo(SemanticStatus.Completed);
        await Assert.That(result.Scopes!.SequenceEqual([new("production code", 3, 2), new("tests", 1, 1, "fewer than two candidates")])).IsTrue();
    }

    public void Dispose()
    {
        try { File.Delete(_db); } catch { /* best effort */ }
    }
}
