using DupLens.Core;
using DupLens.Reporting;
using Microsoft.CodeAnalysis.Sarif;
using Newtonsoft.Json;

namespace DupLens.Tests.Unit;

public sealed class ReportAndBaselineTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "duplens-ws1-" + Guid.NewGuid().ToString("N"));
    private static readonly string[] S1 = TestUnits.Stream(80, 1);
    private static readonly string[] S2 = TestUnits.Stream(80, 500);

    private static ScanResult TwoFamilies()
    {
        var units = new[]
        {
            TestUnits.FromTokens("a", S1), TestUnits.FromTokens("b", S1),
            TestUnits.FromTokens("c", S2), TestUnits.FromTokens("d", S2),
        };
        var families = DuplicateGrouper.Group(units, TestsMode.Separate);
        return new ScanResult(families, units.Length, 4, 1, TimeSpan.FromSeconds(1), false, "msbuild", [], []);
    }

    [Test]
    public async Task FamilyFingerprint_StableAcrossLineShifts()
    {
        var m1 = new List<ExtractedUnit> { TestUnits.FromTokens("a", S1, startLine: 1), TestUnits.FromTokens("b", S1, startLine: 1) };
        var m2 = new List<ExtractedUnit> { TestUnits.FromTokens("a", S1, startLine: 50), TestUnits.FromTokens("b", S1, startLine: 99) };
        await Assert.That(DuplicateGrouper.FamilyFingerprint(m2)).IsEqualTo(DuplicateGrouper.FamilyFingerprint(m1));
    }

    [Test]
    public async Task Baseline_MarksOnlyUnknownFamiliesNew()
    {
        var r = TwoFamilies();
        await Assert.That(r.Families.Count).IsEqualTo(2);
        await new JsonReportWriter().WriteAsync(r with { Families = [r.Families[0]] }, _dir, CancellationToken.None);

        var marked = FamilyComparison.Compare(Path.Combine(_dir, "duplens-report.json"), r.Families);
        await Assert.That(marked[0].IsNew).IsFalse();
        await Assert.That(marked[1].IsNew).IsTrue();
    }

    /// <summary>Fails in the middle of serialization, like a full disk or a lost network share.</summary>
    private sealed class FailingList(CloneFamily first) : IReadOnlyList<CloneFamily>
    {
        public int Count => 2;
        public CloneFamily this[int index] => index == 0 ? first : throw new IOException("disk full");
        public IEnumerator<CloneFamily> GetEnumerator() { yield return this[0]; yield return this[1]; }
        System.Collections.IEnumerator System.Collections.IEnumerable.GetEnumerator() => GetEnumerator();
    }

    [Test]
    public async Task Json_InterruptedWrite_KeepsPreviousReport()
    {
        var r = TwoFamilies();
        var writer = new JsonReportWriter();
        await writer.WriteAsync(r, _dir, CancellationToken.None);
        string path = Path.Combine(_dir, "duplens-report.json");
        string before = await File.ReadAllTextAsync(path);

        await Assert.That(() => writer.WriteAsync(r with { Families = new FailingList(r.Families[0]) }, _dir, CancellationToken.None)).Throws<IOException>();
        await Assert.That(() => writer.WriteAsync(r, _dir, new CancellationToken(canceled: true))).Throws<OperationCanceledException>();
        await Assert.That(await File.ReadAllTextAsync(path)).IsEqualTo(before);
        await Assert.That(Directory.GetFiles(_dir).Single()).IsEqualTo(path);
    }

    [Test]
    public async Task Text_ShowsWarningsAndLoadIssues()
    {
        var r = TwoFamilies() with { Warnings = ["limit"], LoadIssues = [new(LoadIssueKind.ProjectSkipped, "no assembly", "Lib")] };
        await new TextReportWriter().WriteAsync(r, _dir, CancellationToken.None);
        string text = await File.ReadAllTextAsync(Path.Combine(_dir, "duplens-report.txt"));
        await Assert.That(text).Contains("Warning: limit");
        await Assert.That(text).Contains("Incomplete load. Lib. no assembly");
    }

    [Test]
    public async Task GuardClauses_DowngradedToGuardLike()
    {
        string[] guard = ["if", "x", "==", "null", "throw", "new", "ArgumentNullException", "nameof", "x"];
        var families = DuplicateGrouper.Group(
            [TestUnits.FromTokens("a", guard), TestUnits.FromTokens("b", guard)], TestsMode.Separate);
        var f = families.Single();
        await Assert.That(f.Kind).IsEqualTo(CloneKind.GuardLike);
    }

    [Test]
    public async Task Sarif_IsValidAndStructured()
    {
        var r = TwoFamilies();
        await new SarifReportWriter().WriteAsync(r, _dir, CancellationToken.None);
        string path = Path.Combine(_dir, "duplens-report.sarif");
        var log = JsonConvert.DeserializeObject<SarifLog>(await File.ReadAllTextAsync(path));

        await Assert.That(log).IsNotNull();
        await Assert.That(log!.Version).IsEqualTo(SarifVersion.Current);
        var run = log.Runs.Single();
        await Assert.That(run.Tool.Driver.Name).IsEqualTo("DupLens");
        await Assert.That(run.Results.Count).IsEqualTo(r.Families.Count);
        foreach (var res in run.Results)
        {
            await Assert.That(string.IsNullOrEmpty(res.RuleId)).IsFalse();
            await Assert.That(res.PartialFingerprints.ContainsKey("familyFingerprint/v1")).IsTrue();
            await Assert.That(res.RelatedLocations).IsNotEmpty();
        }
        await Assert.That(run.Tool.Driver.Rules).Contains(d => d.Id == "DUP002");
    }

    [Test]
    public async Task Html_IsSelfContained()
    {
        var r = TwoFamilies();
        await new HtmlReportWriter().WriteAsync(r, _dir, CancellationToken.None);
        string html = await File.ReadAllTextAsync(Path.Combine(_dir, "duplens-report.html"));

        await Assert.That(html).Contains("<!doctype html>");
        await Assert.That(html).Contains("const DATA=");
        await Assert.That(html).DoesNotContain("<script src");
        await Assert.That(html).DoesNotContain("<link");
        await Assert.That(html).DoesNotContain("https://");
        await Assert.That(html).DoesNotContain("http://");
        await Assert.That(html).DoesNotContain("cdn");
    }

    [Test]
    public async Task Text_Report_GivesHumanReadableRecommendations()
    {
        var r = TwoFamilies();
        await new TextReportWriter().WriteAsync(r, _dir, CancellationToken.None);
        string text = await File.ReadAllTextAsync(Path.Combine(_dir, "duplens-report.txt"));
        await Assert.That(text).Contains("how to reduce code duplication");
        await Assert.That(text).Contains("Duplicated methods");
        await Assert.That(text).Contains("Recommendation:");
    }

    [Test]
    public async Task ActionableTracksMembersAcrossChanges()
    {
        var a = TestUnits.FromTokens("A", S1);
        ExtractedUnit Copy(string symbol) => a with { Info = a.Info with { SymbolKey = symbol, Name = symbol } };
        var b = Copy("B");
        var c = Copy("C");
        var family = new CloneFamily(CloneKind.ExactT1, [a, b, c], 1, "", false);
        var report = TwoFamilies() with { Families = [family] };
        await new JsonReportWriter().WriteAsync(report, _dir, CancellationToken.None);
        string path = Path.Combine(_dir, "duplens-report.json");
        CloneFamily Compare(params ExtractedUnit[] members) =>
            FamilyComparison.Compare(path, Recommendations.Rank([family with { Members = members }])).Single();

        await Assert.That(Compare(c, b, a with { Info = a.Info with { StartLine = 99 } }).Change).IsEqualTo(FamilyChange.Existing);
        await Assert.That(Compare(a, b, Copy("Renamed")).Change).IsEqualTo(FamilyChange.Existing);
        await Assert.That(Compare(a, c).Change).IsEqualTo(FamilyChange.Reduced);
        var grown = Compare(a, b, c, Copy("D"));
        await Assert.That(grown.BlocksNewCode).IsTrue();
        await Assert.That(grown.Change).IsEqualTo(FamilyChange.Expanded);
        await Assert.That(await Assert.That(grown.AddedMembers!).HasSingleItem()).IsEqualTo("P · D");
        await Assert.That(Compare(Copy("X"), Copy("Y")).BlocksNewCode).IsTrue();
        // Truly semantic members (different content): no exact subgroup, no block.
        var review = family with { Kind = CloneKind.SemanticT4, Members = [Copy("X"), TestUnits.FromTokens("Y", S2)] };
        var flagged = FamilyComparison.Compare(path, Recommendations.Rank([review])).Single();
        await Assert.That(flagged.IsNew).IsTrue();
        await Assert.That(flagged.BlocksNewCode).IsFalse();

        var mixed = family with { Members = [a, b, c, Copy("D") with { Info = Copy("D").Info with { IsTest = true } }] };
        var overlap = FamilyComparison.Compare(path, Recommendations.Rank([mixed])).Single();
        await Assert.That(overlap.Review).IsEqualTo(ReviewLevel.Informational);
        await Assert.That(overlap.BlocksNewCode).IsFalse();
    }

    [Test]
    public async Task ActionableRejectsIncompatibleBaseline()
    {
        Directory.CreateDirectory(_dir);
        string path = Path.Combine(_dir, "invalid.json");
        await File.WriteAllTextAsync(path, "{}");
        await Assert.That(() => FamilyComparison.Compare(path, [])).ThrowsExactly<InvalidDataException>();
    }

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch { /* best effort */ }
    }
}
