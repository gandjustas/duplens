using System.Text.Json;
using DupLens.Core;
using DupLens.Reporting;

namespace DupLens.Tests.Unit;

/// <summary>A family of similar methods shows which of them are copies of each other.</summary>
public sealed class CopySetTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "duplens-sets-" + Guid.NewGuid().ToString("N"));
    private static readonly string[] Body = TestUnits.Stream(100, 1);

    /// <summary>Copies of one variant of the body. The names are unique, everything else is equal.</summary>
    private static IEnumerable<ExtractedUnit> Variant(string name, int gap, int copies)
    {
        var unit = TestUnits.FromTokens(name, [.. Body.Take(gap), "x" + name, .. Body.Skip(gap)]);
        return Enumerable.Range(1, copies).Select(i => unit with { Info = unit.Info with { SymbolKey = name + i, Name = name + i } });
    }

    private static CloneFamily Family(params IEnumerable<ExtractedUnit>[] parts) =>
        Recommendations.Rank(DuplicateGrouper.Group([.. parts.SelectMany(p => p)], TestsMode.Separate)).Single(Baseline.IsLogical);

    private async Task<string> ReportAsync(IReportWriter writer, string extension, CloneFamily family)
    {
        var result = new ScanResult([family], family.Members.Count, 1, 1, TimeSpan.FromSeconds(1), false, "msbuild", [], []);
        await writer.WriteAsync(result, _dir, CancellationToken.None);
        return await File.ReadAllTextAsync(Path.Combine(_dir, "duplens-report." + extension));
    }

    [Test]
    public async Task Sets_AreListedLargestFirst_AndTheFirstIsTheCore()
    {
        var f = Family(Variant("A", 20, 2), Variant("B", 40, 3), Variant("C", 60, 1));
        var sets = f.CopySets();
        await Assert.That(string.Join(" | ", sets.Select(s => string.Join(",", s.Members.Select(m => m.Info.Name))))).IsEqualTo("B1,B2,B3 | A1,A2");
        await Assert.That(sets[0].Members.SequenceEqual(f.CoreMembers)).IsTrue();
        await Assert.That(sets.Any(s => s.LiteralsDiffer)).IsFalse();
    }

    [Test]
    public async Task WholeFamilyOfCopies_HasNoSetsInside()
    {
        var f = Family(Variant("A", 20, 4));
        await Assert.That(f.CopySets()).IsEmpty();
        await Assert.That(CloneKindLabels.Of(f)).IsEqualTo("T1 exact copies");
    }

    [Test]
    public async Task CopiesWithOtherLiterals_AreMarked()
    {
        var a = Variant("A", 20, 3).ToList();
        a[1] = a[1] with { ShapeHash = TestUnits.H("other literal"), RawTokenHash = TestUnits.H("other text") };
        var f = Family(a, Variant("B", 40, 2));
        await Assert.That(f.CopySets()[0].LiteralsDiffer).IsTrue();
        await Assert.That(f.CopySets()[1].LiteralsDiffer).IsFalse();
        await Assert.That(f.Kind).IsEqualTo(CloneKind.ExactT1); // the strongest pair
        await Assert.That(f.Advice!.Action).IsEqualTo(RefactoringAction.Parameterize);
        await Assert.That(f.Advice.Keep).Contains("values of literals");
        await Assert.That(await ReportAsync(new TextReportWriter(), "txt", f)).Contains("3 × A1, A2, A3 (literals differ)");
    }

    [Test]
    public async Task Text_ShowsSetsInsteadOfCallingCloseMethodsWeak()
    {
        string text = await ReportAsync(new TextReportWriter(), "txt", Family(Variant("A", 20, 2), Variant("B", 40, 6), Variant("C", 60, 1)));
        await Assert.That(text).Contains("T1 exact copies and similar methods: methods 9");
        await Assert.That(text).Contains("Sets of copies: 2, methods in them: 8 of 9.");
        await Assert.That(text).Contains("6 × B1, B2, B3, B4 … +2");
        await Assert.That(text).Contains("Similar, but without copies in the group: C1.");
        await Assert.That(text).Contains("Sets of copies inside: 2.");
        await Assert.That(text).DoesNotContain("connected weaker");
    }

    [Test]
    public async Task LongLists_AreCut()
    {
        var singles = Enumerable.Range(0, 30).Select(i => Variant("S" + i + "_", 5 + 3 * i, 1));
        var f = Family([Variant("A", 50, 2), .. singles]);
        await Assert.That(f.Satellites!.Count).IsEqualTo(30);
        await Assert.That(f.Hint).Contains(" … +22");
        string text = await ReportAsync(new TextReportWriter(), "txt", f);
        await Assert.That(text.Split('\n').Max(l => l.Length)).IsLessThan(600);
    }

    [Test]
    public async Task JsonAndHtml_HaveTheSets()
    {
        var f = Family(Variant("A", 20, 2), Variant("B", 40, 3));
        using var json = JsonDocument.Parse(await ReportAsync(new JsonReportWriter(), "json", f));
        var result = json.RootElement.GetProperty("result");
        var sets = result.GetProperty("families")[0].GetProperty("copySets").EnumerateArray()
            .Select(s => string.Join(",", s.GetProperty("members").EnumerateArray()
                .Select(i => result.GetProperty("units")[i.GetInt32()].GetProperty("info").GetProperty("name").GetString())));
        await Assert.That(string.Join(" | ", sets)).IsEqualTo("B1,B2,B3 | A1,A2");
        await Assert.That(await ReportAsync(new HtmlReportWriter(), "html", f)).Contains("\"copySets\":[{\"count\":3,\"names\":\"B1, B2, B3\",\"literals\":false}");
    }

    public void Dispose()
    {
        GC.SuppressFinalize(this);
        try { Directory.Delete(_dir, recursive: true); } catch { /* best effort */ }
    }
}
