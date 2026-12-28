using System.Text.Json;
using DupLens.Core;
using DupLens.Reporting;

namespace DupLens.Tests.Unit;

/// <summary>JSON schema 2: one directory of methods, index references everywhere else.</summary>
public sealed class CompactJsonTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "duplens-json-" + Guid.NewGuid().ToString("N"));
    private static readonly string[] S1 = TestUnits.Stream(100, 1);

    private static ExtractedUnit Unit(string symbol, string[] tokens)
    {
        var u = TestUnits.FromTokens(tokens == S1 ? "same" : symbol, tokens);
        return u with { Info = u.Info with { SymbolKey = symbol, Name = symbol } };
    }

    /// <summary>Two exact copies plus a gapped satellite, with a second family sharing one method.</summary>
    private static ScanResult Result()
    {
        var gapped = Unit("D", [.. S1.Take(50), "zz", "yy", .. S1.Skip(50)]);
        var families = Recommendations.Rank(DuplicateGrouper.Group([Unit("A", S1), Unit("B", S1), gapped], TestsMode.Separate));
        var divergent = new CloneFamily(CloneKind.BehaviorDivergent, [gapped, Unit("E", TestUnits.Stream(60, 7))], 1, "", false);
        return new ScanResult([.. families, divergent], 4, 4, 1, TimeSpan.FromSeconds(1), false, "msbuild", [], []);
    }

    private async Task<JsonElement> WriteAsync(ScanResult result, bool details = false)
    {
        await new JsonReportWriter(details).WriteAsync(result, _dir, CancellationToken.None);
        using var doc = JsonDocument.Parse(await File.ReadAllTextAsync(Path.Combine(_dir, "duplens-report.json")));
        return doc.RootElement.Clone();
    }

    [Test]
    public async Task EveryMethodIsDescribedOnce_AndReferencesResolve()
    {
        var expected = Result();
        var root = await WriteAsync(expected);
        await Assert.That(root.GetProperty("schemaVersion").GetInt32()).IsEqualTo(2);

        var result = root.GetProperty("result");
        string[] symbols = [.. result.GetProperty("units").EnumerateArray().Select(u => u.GetProperty("info").GetProperty("symbolKey").GetString()!)];
        await Assert.That(symbols.Order(StringComparer.Ordinal).SequenceEqual(["A", "B", "D", "E"])).IsTrue();
        string Name(JsonElement index) => "P · " + symbols[index.GetInt32()];

        var families = result.GetProperty("families").EnumerateArray().ToList();
        await Assert.That(families.Count).IsEqualTo(expected.Families.Count);
        foreach (var (json, f) in families.Zip(expected.Families))
        {
            await Assert.That(json.GetProperty("members").EnumerateArray().Select(Name).SequenceEqual(f.Members.Select(MemberId.Of))).IsTrue();
            await Assert.That(json.GetProperty("familyFingerprint").GetString()).IsEqualTo(f.FamilyFingerprint.ToHex());
            if (f.Edges is not null)
                await Assert.That(json.GetProperty("edges").EnumerateArray().Select(e => (Name(e.GetProperty("a")), Name(e.GetProperty("b")), e.GetProperty("kind").GetString()!))
                    .SequenceEqual(f.Edges.Select(e => (e.A, e.B, e.Kind.ToString())))).IsTrue();
            if (f.Satellites is not null)
                await Assert.That(json.GetProperty("satellites").EnumerateArray().Select(Name).SequenceEqual(f.Satellites)).IsTrue();
        }
    }

    /// <summary>The fields named in docs/json-report.md, helper properties of the record do not leak.</summary>
    [Test]
    public async Task Cost_HasOnlyTheDocumentedFields()
    {
        var family = (await WriteAsync(Result())).GetProperty("result").GetProperty("families")[0];
        await Assert.That(string.Join(' ', family.GetProperty("cost").EnumerateObject().Select(p => p.Name))).IsEqualTo("sharedTokens effects dependencies scope");
    }

    /// <summary>Equally named methods of two project pairs share a fingerprint but are different findings.</summary>
    [Test]
    public async Task DivergentPairs_OfDifferentProjects_AreNotMerged()
    {
        ExtractedUnit In(string project, string symbol) =>
            TestUnits.FromTokens(symbol, S1, project: project, file: $"/src/{project}/{symbol}.cs");
        CloneFamily Pair(string left, string right)
        {
            ExtractedUnit a = In(left, "X"), b = In(right, "Y");
            return new CloneFamily(CloneKind.BehaviorDivergent, [a, b], 1, "", false, FamilyFingerprint: DuplicateGrouper.FamilyFingerprint([a, b]),
                Edges: [new CloneEdge(MemberId.Of(a), MemberId.Of(b), CloneKind.BehaviorDivergent)]);
        }
        var merged = DuplicateGrouper.MergeDivergent([Pair("P1", "P2"), Pair("P3", "P4"), Pair("P1", "P2")]);
        await Assert.That(merged.Count).IsEqualTo(2);
        await Assert.That(merged[0].FamilyFingerprint).IsEqualTo(merged[1].FamilyFingerprint);
        await WriteAsync(new ScanResult(merged, 4, 4, 4, TimeSpan.Zero, false, "msbuild", [], []));
    }

    [Test]
    public async Task DetectionFeatures_AreWrittenOnlyOnRequest()
    {
        var compact = await WriteAsync(Result());
        await Assert.That(compact.GetRawText()).DoesNotContain("subtreeBag");
        await Assert.That(compact.GetProperty("result").GetProperty("units")[0].TryGetProperty("details", out _)).IsFalse();

        var detailed = (await WriteAsync(Result(), details: true)).GetProperty("result").GetProperty("units")[0].GetProperty("details");
        await Assert.That(detailed.GetProperty("tokens").GetArrayLength()).IsEqualTo(100);
        await Assert.That(detailed.GetProperty("subtreeBag").GetArrayLength()).IsGreaterThan(0);
        await Assert.That(detailed.TryGetProperty("canonicalText", out _)).IsFalse();
    }

    [Test]
    public async Task Baseline_FromNewerSchemaOrWithBrokenReference_IsRejected()
    {
        await WriteAsync(Result());
        string path = Path.Combine(_dir, "duplens-report.json");
        string json = await File.ReadAllTextAsync(path);

        await File.WriteAllTextAsync(path, json.Replace("\"schemaVersion\":2", "\"schemaVersion\":3", StringComparison.Ordinal));
        await Assert.That(() => FamilyComparison.Compare(path, [])).ThrowsExactly<InvalidDataException>();
        await File.WriteAllTextAsync(path, json.Replace("\"members\":[0,", "\"members\":[99,", StringComparison.Ordinal));
        await Assert.That(() => FamilyComparison.Compare(path, [])).ThrowsExactly<InvalidDataException>();
    }

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch { /* best effort */ }
    }
}
