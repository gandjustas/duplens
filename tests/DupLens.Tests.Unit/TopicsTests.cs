using DupLens.Core;
using DupLens.Reporting;

namespace DupLens.Tests.Unit;

/// <summary>Findings about the same pair of copied types stand together and take one place in the list.</summary>
public sealed class TopicsTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "duplens-topics-" + Guid.NewGuid().ToString("N"));

    private static ExtractedUnit Unit(string type, string name, bool test = false)
    {
        var u = TestUnits.FromTokens($"{type}.{name}", TestUnits.Stream(60, 1));
        return u with { Info = u.Info with { OwnerType = "App." + type, Name = name, IsTest = test } };
    }

    private static CloneFamily Family(string name, double priority, ReviewLevel review, bool test, params string[] types) =>
        new(CloneKind.RenamedT2, types.Select(t => Unit(t, name, test)).ToList(), priority, "hint " + name, test,
            FamilyFingerprint: TestUnits.H(name), Review: review);

    private static CloneFamily Inspect(string name, double priority, params string[] types) => Family(name, priority, ReviewLevel.Inspect, false, types);

    private static string Names(IEnumerable<CloneFamily> families) => string.Join(" ", families.Select(f => f.Members[0].Info.Name));

    [Test]
    public async Task FindingsOfTheSameTypes_FollowTheBestOne()
    {
        var ordered = Topics.Order([Inspect("Load", 9, "A", "B"), Inspect("Other", 8, "C", "D"), Inspect("Save", 2, "B", "A"), Inspect("Third", 1, "A", "B", "E")]);
        await Assert.That(Names(ordered)).IsEqualTo("Load Save Third Other");
        await Assert.That(string.Join(" ", Topics.Group(ordered).Select(t => t.Count))).IsEqualTo("3 1");
        await Assert.That(ordered[2].Topic).IsEqualTo(TestUnits.H("Load").ToHex());
        await Assert.That(ordered[3].Topic).IsNull();
        await Assert.That(Topics.Types(ordered.Take(3))).IsEquivalentTo(["A", "B", "E"]);
    }

    [Test]
    public async Task TopicWithAnExtractFinding_StandsAmongExtracts()
    {
        var ordered = Topics.Order([Inspect("Noisy", 50, "A", "B"), Family("Exact", 1, ReviewLevel.Extract, false, "A", "B"), Family("Alone", 5, ReviewLevel.Extract, false, "C", "D")]);
        await Assert.That(Names(ordered)).IsEqualTo("Alone Exact Noisy");
    }

    /// <summary>One common type, copies inside one type, and tests against main code are separate decisions.</summary>
    [Test]
    public async Task UnrelatedFindings_StayApart()
    {
        var ordered = Topics.Order([Inspect("One", 5, "A", "B"), Inspect("Two", 4, "A", "C"), Inspect("Inner", 3, "A", "A"), Inspect("Inner2", 2, "A", "A"),
            Family("InTests", 1, ReviewLevel.Inspect, true, "A", "B")]);
        await Assert.That(ordered.All(f => f.Topic is null)).IsTrue();
        await Assert.That(Names(ordered)).IsEqualTo("One Two Inner Inner2 InTests");
    }

    /// <summary>A pattern across dozens of types must not chain unrelated findings together.</summary>
    [Test]
    public async Task WidespreadFinding_StartsNoTopic()
    {
        string[] many = [.. Enumerable.Range(0, 30).Select(i => "T" + i)];
        var ordered = Topics.Order([Inspect("Everywhere", 5, many), Inspect("Pair", 4, "T1", "T2")]);
        await Assert.That(ordered.All(f => f.Topic is null)).IsTrue();
    }

    [Test]
    public async Task Text_NumbersTopicsAndKeepsBlockingFindingsInFull()
    {
        var families = Topics.Order([Inspect("Load", 9, "A", "B"), Inspect("Save", 2, "A", "B"),
            Inspect("Added", 1, "A", "B") with { Change = FamilyChange.New, IsNew = true }, Inspect("Other", 1, "C", "D")]);
        var result = new ScanResult(families, 8, 8, 1, TimeSpan.FromSeconds(1), false, "msbuild", [], [], FailOn: FailOnPolicy.New);
        await new TextReportWriter().WriteAsync(result, _dir, CancellationToken.None);
        string text = await File.ReadAllTextAsync(Path.Combine(_dir, "duplens-report.txt"));
        await Assert.That(text).Contains("Topic: findings about the same types: 3 (A, B)");
        await Assert.That(text).Contains("    + ").And.Contains("Save");
        await Assert.That(text).DoesNotContain("hint Save");
        await Assert.That(text).Contains("hint Added");
        await Assert.That(text).Contains("[2] ").And.Contains("hint Other");
    }

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch (IOException) { /* best effort */ }
    }
}
