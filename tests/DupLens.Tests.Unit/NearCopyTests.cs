using System.Text.Json;
using DupLens.Core;
using DupLens.Reporting;
using DupLens.Roslyn;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace DupLens.Tests.Unit;

/// <summary>Pairs with different behavior that are one text with a few other names are worth a look.
/// They are shown apart from clones and never fail the build.</summary>
public sealed class NearCopyTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "duplens-near-" + Guid.NewGuid().ToString("N"));

    private const string Body = """
        var total = 0;
        foreach (var line in lines)
        {
          var parts = line.Split(';');
          if (parts.Length < 2 || parts[0].Length == 0) continue;
          total += parts[1].Trim().Length;
          if (total > 1000) return -1;
        }
        Save(total);
        return total;
        """;

    private static ExtractedUnit Unit(string name, string body, bool test = false)
    {
        var (model, node) = TestCompilation.Method(
            $"class C {{ static void Save(int n) {{ }} static void Drop(int n) {{ }} static void Send(int n) {{ }}\nint {name}(string[] lines)\n{{\n{body}\n}} }}", name);
        var shape = ShapeNormalizer.Normalize(node, model);
        var (content, api, refs) = ContentAnalyzer.Analyze(node, model);
        var (behavior, sig) = BehaviorAnalyzer.Analyze((MethodDeclarationSyntax)node, model);
        var info = new UnitInfo($"/src/{name}.cs", "P", "net10.0", "M:C." + name, UnitKind.Method, "C", name, 0, 100, 1, 40, shape.TokenCount, shape.StatementCount, test);
        return new ExtractedUnit(info, shape.RawTokenHash, shape.ShapeHash, shape.ShapeHashP, content, shape.Tokens, shape.SubtreeBag,
            Winnowing.Compute(shape.Tokens), api, refs, Behavior: behavior, BehaviorSig: sig);
    }

    private static readonly ExtractedUnit Save = Unit("A", Body), Drop = Unit("B", Body.Replace("Save(", "Drop(", StringComparison.Ordinal)),
        Send = Unit("D", Body.Replace("Save(", "Send(", StringComparison.Ordinal));

    private static CloneFamily Pair(ExtractedUnit a, ExtractedUnit b, CloneKind kind = CloneKind.BehaviorDivergent) =>
        new(kind, [a, b], 10, "", a.Info.IsTest && b.Info.IsTest);

    [Test]
    public async Task OtherCall_IsRaisedWithAdvice_ButIsNotAClone()
    {
        var f = Recommendations.Rank([Pair(Save, Drop)]).Single();
        await Assert.That(f.Review).IsEqualTo(ReviewLevel.Inspect);
        await Assert.That(f.Advice!.Action).IsEqualTo(RefactoringAction.Parameterize);
        await Assert.That(string.Join(' ', f.Advice.Keep)).Contains("Save / Drop");
        await Assert.That(ReportMessages.Advice(f)).Contains("turn into one method");
        await Assert.That(Baseline.IsLogical(f)).IsFalse();
        await Assert.That(f.BlocksNewCode).IsFalse();
        await Assert.That(InformationalSummary.Of([f])).IsEmpty();
    }

    /// <summary>Same names, other computation: nothing to pass as a parameter.</summary>
    [Test]
    [Arguments("total += parts", "total -= parts")]
    [Arguments("continue;", "break;")]
    [Arguments("return total;", "return -total;")]
    [Arguments("parts.Length < 2", "parts.Length > 2")]
    public async Task OtherOperator_StaysInformational(string from, string to)
    {
        var f = Recommendations.Rank([Pair(Save, Unit("B", Body.Replace(from, to, StringComparison.Ordinal)))]).Single();
        await Assert.That(f.Review).IsEqualTo(ReviewLevel.Informational);
        await Assert.That(InformationalSummary.Of([f])).HasSingleItem();
    }

    [Test]
    public async Task ShortOrLooselySimilarMethods_AreNotNearCopies()
    {
        await Assert.That(NearCopy.Is(Unit("A", "Save(lines.Length); return lines.Length;"), Unit("B", "Drop(lines.Length); return lines.Length;"))).IsFalse();
        string longer = Body.Replace("Save(total);", "Drop(total); Send(total); Drop(total + 1); Send(total + 2);", StringComparison.Ordinal);
        await Assert.That(NearCopy.Is(Save, Unit("B", longer))).IsFalse();
        await Assert.That(NearCopy.Is(Save, Unit("B", Body.Replace("Save(total);", "Save(total); Drop(total);", StringComparison.Ordinal)))).IsTrue();
    }

    [Test]
    public async Task TestAndMainCode_IsNotRaised()
    {
        var test = Unit("B", Body.Replace("Save(", "Drop(", StringComparison.Ordinal), test: true);
        await Assert.That(Recommendations.Rank([Pair(Save, test)]).Single().Review).IsEqualTo(ReviewLevel.Informational);
    }

    [Test]
    public async Task Reports_ShowPairsOfOneMethodAsOneGroup()
    {
        var families = Recommendations.Rank([Pair(Save, Drop), Pair(Drop, Send), Pair(Save, Send)]);
        await Assert.That(NearCopy.Groups(families).Single().Members.Count).IsEqualTo(3);

        var result = new ScanResult(families, 3, 3, 1, TimeSpan.FromSeconds(1), false, "msbuild", [], []);
        foreach (var writer in new IReportWriter[] { new TextReportWriter(), new HtmlReportWriter(), new SarifReportWriter(), new JsonReportWriter() })
            await writer.WriteAsync(result, _dir, CancellationToken.None);
        async Task<string> ReadAsync(string extension) => await File.ReadAllTextAsync(Path.Combine(_dir, "duplens-report." + extension));

        string text = await ReadAsync("txt");
        await Assert.That(text).Contains("Near copies: groups 1, methods 3");
        await Assert.That(text).Contains("Save / Drop");
        await Assert.That(text).DoesNotContain("Informational");
        await Assert.That(await ReadAsync("html")).Contains("\"group\":\"NearCopy\"");
        await Assert.That(await ReadAsync("sarif")).Contains("Near copies: groups 1");
        using var json = JsonDocument.Parse(await ReadAsync("json"));
        await Assert.That(json.RootElement.GetProperty("result").GetProperty("nearCopies")[0].GetProperty("members").GetArrayLength()).IsEqualTo(3);
    }

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch { /* best effort */ }
    }
}
