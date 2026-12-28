using System.Text.Json;
using DupLens.Core;
using DupLens.Reporting;
using Microsoft.CodeAnalysis.Sarif;
using Newtonsoft.Json;

namespace DupLens.Tests.Unit;

/// <summary>Informational findings are folded by reason, and every report shows T4 coverage.</summary>
public sealed class InformationalReportTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "duplens-info-" + Guid.NewGuid().ToString("N"));

    private static CloneFamily Family(CloneKind kind, string a, string b) => new(kind,
        [TestUnits.FromTokens(a, TestUnits.Stream(60, 1)), TestUnits.FromTokens(b, TestUnits.Stream(60, 1))], 1, "hint " + a, false)
        { Review = kind == CloneKind.RenamedT2 ? ReviewLevel.Inspect : ReviewLevel.Informational };

    private static ScanResult Result(InformationalDetail detail) => new(
        [Family(CloneKind.RenamedT2, "Real1", "Real2"), Family(CloneKind.BehaviorDivergent, "Div1", "Div2"),
         Family(CloneKind.BehaviorDivergent, "Div2", "Div3"), Family(CloneKind.GuardLike, "Guard1", "Guard2")],
        8, 8, 1, TimeSpan.FromSeconds(1), false, "msbuild", [], [],
        SemanticStatus: SemanticStatus.Partial, SemanticWarning: "part is skipped",
        SemanticScopes: [new("production code", 90, 70), new("tests", 5000, 4000, "limit exceeded")], Informational: detail);

    private async Task<string> WriteAsync(IReportWriter writer, InformationalDetail detail, string extension)
    {
        await writer.WriteAsync(Result(detail), _dir, CancellationToken.None);
        return await File.ReadAllTextAsync(Path.Combine(_dir, "duplens-report." + extension));
    }

    [Test]
    public async Task Summary_CountsGroupsAndDistinctMethodsByReason()
    {
        var groups = InformationalSummary.Of(Result(InformationalDetail.Summary).Families);
        await Assert.That(groups.Select(g => (g.Kind, g.Families.Count, g.Methods))
            .SequenceEqual([(CloneKind.BehaviorDivergent, 2, 3), (CloneKind.GuardLike, 1, 2)])).IsTrue();
        await Assert.That(groups.All(g => g.Reason.Length > 0)).IsTrue();
    }

    [Test]
    public async Task Text_ListsInformationalFamiliesOnlyOnRequest()
    {
        string summary = await WriteAsync(new TextReportWriter(), InformationalDetail.Summary, "txt");
        await Assert.That(summary).Contains("different behavior: groups 2, methods 3");
        await Assert.That(summary).DoesNotContain("hint Div1");
        await Assert.That(await WriteAsync(new TextReportWriter(), InformationalDetail.Full, "txt")).Contains("hint Div1");
    }

    [Test]
    public async Task Sarif_CountsInformationalFamiliesInNotifications()
    {
        var run = JsonConvert.DeserializeObject<SarifLog>(await WriteAsync(new SarifReportWriter(), InformationalDetail.Summary, "sarif"))!.Runs.Single();
        await Assert.That(run.Results).HasSingleItem(r => r.RuleId == "DUP001");
        var notes = run.Invocations.Single().ToolExecutionNotifications.Where(n => n.Level == FailureLevel.Note).ToList();
        await Assert.That(notes).Contains(n => n.Message.Text.Contains("different behavior: groups 2", StringComparison.Ordinal));

        run = JsonConvert.DeserializeObject<SarifLog>(await WriteAsync(new SarifReportWriter(), InformationalDetail.Full, "sarif"))!.Runs.Single();
        await Assert.That(run.Results.Count).IsEqualTo(4);
    }

    [Test]
    public async Task EveryFileReport_ShowsSemanticCoverage()
    {
        const string searched = "T4, production code: candidates 70 of 90 methods, checked.";
        const string skipped = "T4, tests: candidates 4000 of 5000 methods, skipped, limit exceeded.";
        foreach (var (writer, extension) in new (IReportWriter, string)[] { (new TextReportWriter(), "txt"), (new HtmlReportWriter(), "html"), (new SarifReportWriter(), "sarif") })
        {
            string text = await WriteAsync(writer, InformationalDetail.Summary, extension);
            await Assert.That(text).Contains(searched);
            await Assert.That(text).Contains(skipped);
        }
        using var json = JsonDocument.Parse(await WriteAsync(new JsonReportWriter(), InformationalDetail.Summary, "json"));
        var result = json.RootElement.GetProperty("result");
        await Assert.That(result.GetProperty("semanticScopes")[1].GetProperty("skipped").GetString()).IsEqualTo("limit exceeded");
        await Assert.That(result.GetProperty("informational")[0].GetProperty("families").GetInt32()).IsEqualTo(2);
        await Assert.That(result.GetProperty("families").GetArrayLength()).IsEqualTo(4); // JSON always keeps the details
    }

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch { /* best effort */ }
    }
}
