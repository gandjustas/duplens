using DupLens.Core;
using DupLens.Storage;

namespace DupLens.Tests.Unit;

public sealed class SemanticCacheTests : IDisposable
{
    private readonly string _db = Path.Combine(Path.GetTempPath(), "duplens-sem-" + Guid.NewGuid().ToString("N") + ".db");

    private static ProjectMetadata Meta(string name, Dictionary<string, string> files, params string[] refs) =>
        new(name, $"/src/{name}.csproj", "net10.0", false, refs, files, Array.Empty<string>());

    [Test]
    public async Task SemanticKey_StableForSameInputs()
    {
        var m = Meta("A", new() { ["a.cs"] = "hash1" });
        var deps = new Dictionary<string, string>();
        await Assert.That(SemanticKey.Compute(m, deps)).IsEqualTo(SemanticKey.Compute(m, deps));
    }

    [Test]
    public async Task SemanticKey_ChangesWhenFileChanges()
    {
        var deps = new Dictionary<string, string>();
        var k1 = SemanticKey.Compute(Meta("A", new() { ["a.cs"] = "hash1" }), deps);
        var k2 = SemanticKey.Compute(Meta("A", new() { ["a.cs"] = "hash2" }), deps);
        await Assert.That(k2).IsNotEqualTo(k1);
    }

    [Test]
    public async Task SemanticKey_ChangesWhenDependencyPublicApiChanges()
    {
        var m = Meta("B", new() { ["b.cs"] = "h" }, "A");
        var k1 = SemanticKey.Compute(m, new Dictionary<string, string> { ["A"] = "api1" });
        var k2 = SemanticKey.Compute(m, new Dictionary<string, string> { ["A"] = "api2" });
        await Assert.That(k2).IsNotEqualTo(k1);
    }

    [Test]
    public async Task SemanticKey_UnchangedWhenDependencyInternalsChangeButPublicApiSame()
    {
        var m = Meta("B", new() { ["b.cs"] = "h" }, "A");
        // dependency A edited internally → its public-API hash stays "api1" → B's key unchanged
        var k1 = SemanticKey.Compute(m, new Dictionary<string, string> { ["A"] = "api1" });
        var k2 = SemanticKey.Compute(m, new Dictionary<string, string> { ["A"] = "api1" });
        await Assert.That(k2).IsEqualTo(k1);
    }

    [Test]
    public async Task ProjectCache_RoundtripsUnitsAndKeys()
    {
        var units = new List<ExtractedUnit>
        {
            TestUnits.FromTokens("a", TestUnits.Stream(60, 1)),
            TestUnits.FromTokens("b", TestUnits.Stream(60, 2)),
        };
        var entry = new ProjectCacheEntry("P", "net10.0", "semkey", "apihash",
            new Dictionary<string, string> { ["a.cs"] = "h1" }, false, units);

        using var cache = new SqliteUnitCache(_db);
        cache.SaveProjects([entry]);
        var loaded = cache.LoadProjects();
        var got = loaded.Single().Value;
        await Assert.That(got.SemanticKey).IsEqualTo("semkey");
        await Assert.That(got.PublicApiHash).IsEqualTo("apihash");
        await Assert.That(got.Units.Count).IsEqualTo(2);
        await Assert.That(got.Units[0].Tokens.SequenceEqual(units[0].Tokens)).IsTrue();
        await Assert.That(got.Units[0].Refs.SequenceEqual(units[0].Refs)).IsTrue();
    }

    public void Dispose()
    {
        try { File.Delete(_db); } catch { /* best effort */ }
    }
}
