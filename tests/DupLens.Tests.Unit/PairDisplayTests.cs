using System.Globalization;
using DupLens.Core;
using DupLens.Reporting;

namespace DupLens.Tests.Unit;

/// <summary>P1 (review-38a44d6): per-pair categories/evidence/fragments visible in text and HTML,
/// satellites labelled separately from the family kind.</summary>
public sealed class PairDisplayTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "duplens-p1-" + Guid.NewGuid().ToString("N"));
    private static readonly string[] S1 = TestUnits.Stream(100, 1);

    private static ScanResult MixedFamilyResult()
    {
        var a = TestUnits.FromTokens("A", S1);
        ExtractedUnit Copy(string symbol) => a with { Info = a.Info with { SymbolKey = symbol, Name = symbol } };
        string[] gapped = [.. S1.Take(50), "zz", "yy", .. S1.Skip(50)];
        var d = TestUnits.FromTokens("D", gapped) with
        {
            Info = TestUnits.FromTokens("D", gapped).Info with { SymbolKey = "D", Name = "D" },
            Refs = [new SymbolRef("M:System.Console.WriteLine(System.String)", EdgeKind.Calls)]
        };
        var families = Recommendations.Rank(DuplicateGrouper.Group([Copy("A"), Copy("B"), d], TestsMode.Separate));
        return new ScanResult(families, 3, 3, 1, TimeSpan.FromSeconds(1), false, "msbuild", [], []);
    }

    [Test]
    public async Task Text_ShowsPerPairEdges_WithEvidenceAndSatellites()
    {
        await new TextReportWriter().WriteAsync(MixedFamilyResult(), _dir, CancellationToken.None);
        string text = await File.ReadAllTextAsync(Path.Combine(_dir, "duplens-report.txt"));

        await Assert.That(text).Contains("Links (");
        await Assert.That(text).Contains("equal hashes");                       // exact class edge A↔B
        await Assert.That(text).Contains("A ↔ D [T3 copies with changes");                // verified satellite edge, named pair
        await Assert.That(text).Contains("shape 0" + CultureInfo.CurrentCulture.NumberFormat.NumberDecimalSeparator); // per-edge evidence values
        await Assert.That(text).Contains("Satellites (outside the core, connected weaker): D");
        // The exact core has hash identity — no family-level similarity line; the T3 evidence
        // lives on the A↔D edge instead (that is the point of per-pair display).
        await Assert.That(text).DoesNotContain("Similarity (pair");
    }

    [Test]
    public async Task GappedPair_FamilyEvidenceNamesItsPair()
    {
        var a = TestUnits.FromTokens("A", S1);
        string[] gapped = [.. S1.Take(50), "zz", "yy", .. S1.Skip(50)];
        var b = TestUnits.FromTokens("B", gapped);
        var families = DuplicateGrouper.Group([a, b], TestsMode.Separate);
        var result = new ScanResult(families, 2, 2, 1, TimeSpan.FromSeconds(1), false, "msbuild", [], []);

        await new TextReportWriter().WriteAsync(result, _dir, CancellationToken.None);
        string text = await File.ReadAllTextAsync(Path.Combine(_dir, "duplens-report.txt"));
        await Assert.That(text).Contains("Similarity (pair");

        await new HtmlReportWriter().WriteAsync(result, _dir, CancellationToken.None);
        string html = await File.ReadAllTextAsync(Path.Combine(_dir, "duplens-report.html"));
        await Assert.That(html).Contains("\"evidencePair\":[");
    }

    [Test]
    public async Task Text_PureExactClass_ListsHashPairs()
    {
        var a = TestUnits.FromTokens("A", S1);
        ExtractedUnit Copy(string symbol) => a with { Info = a.Info with { SymbolKey = symbol, Name = symbol } };
        var families = DuplicateGrouper.Group([Copy("A"), Copy("B"), Copy("C")], TestsMode.Separate);
        var result = new ScanResult(families, 3, 3, 1, TimeSpan.FromSeconds(1), false, "msbuild", [], []);
        await new TextReportWriter().WriteAsync(result, _dir, CancellationToken.None);
        string text = await File.ReadAllTextAsync(Path.Combine(_dir, "duplens-report.txt"));

        await Assert.That(text).Contains("Links (3)");
        await Assert.That(text).Contains("A↔B");
        await Assert.That(text).DoesNotContain("Satellites");
    }

    [Test]
    public async Task Html_EmbedsEdgesSatellitesAndEvidencePair()
    {
        await new HtmlReportWriter().WriteAsync(MixedFamilyResult(), _dir, CancellationToken.None);
        string html = await File.ReadAllTextAsync(Path.Combine(_dir, "duplens-report.html"));

        await Assert.That(html).Contains("\"edges\":[");
        await Assert.That(html).Contains("\"satellites\":[");
        await Assert.That(html).Contains("\"kindLabel\":\"T3 copies with changes\"");          // per-edge category
        await Assert.That(html).Contains("Links (");                              // renderer section
        await Assert.That(html).Contains("satellites (outside the core)");
        await Assert.That(html).DoesNotContain("<script src");                    // still self-contained
    }

    public void Dispose()
    {
        GC.SuppressFinalize(this);
        try { Directory.Delete(_dir, recursive: true); } catch { /* best effort */ }
    }
}
