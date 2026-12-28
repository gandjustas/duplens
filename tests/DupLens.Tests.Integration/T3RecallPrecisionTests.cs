using DupLens.Core;
using DupLens.Roslyn;

namespace DupLens.Tests.Integration;

public sealed class T3RecallPrecisionTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "duplens-t3-" + Guid.NewGuid().ToString("N"));

    [Test]
    public async Task SyntheticT3_RecallAtLeast90_PrecisionAtLeast95()
    {
        var groups = SyntheticCorpus.Generate(_dir);
        SyntheticCorpus.AssertCompiles(Directory.EnumerateFiles(_dir, "*.cs").Select(File.ReadAllText));

        var opts = new ScanOptions(Path.Combine(_dir, "T3Corp.csproj"));
        var batch = await new RoslynUnitSource().ExtractAsync(opts, CancellationToken.None);
        var families = DuplicateGrouper.Group(batch.Units, TestsMode.Separate);

        int Group(ExtractedUnit u) =>
            groups.TryGetValue(Path.GetFileName(u.Info.FilePath), out var g) ? g : -2;

        var logical = families.Where(f => f.Kind != CloneKind.ShapeOnly).ToList();
        int tp = 0, fp = 0;
        foreach (var f in logical)
        {
            for (int a = 0; a < f.Members.Count; a++)
                for (int b = a + 1; b < f.Members.Count; b++)
                {
                    int ga = Group(f.Members[a]), gb = Group(f.Members[b]);
                    if (ga >= 0 && ga == gb) tp++;
                    else fp++;
                }
        }

        int expectedPairs = batch.Units.Where(u => Group(u) >= 0)
            .GroupBy(Group).Sum(g => g.Count() * (g.Count() - 1) / 2);
        double recall = expectedPairs == 0 ? 0 : (double)tp / expectedPairs;
        double precision = tp + fp == 0 ? 1 : (double)tp / (tp + fp);

        Console.WriteLine($"units={batch.Units.Count} families={families.Count} logical={logical.Count} " +
                       $"tp={tp} fp={fp} expected={expectedPairs} recall={recall:P1} precision={precision:P1}");
        foreach (var f in families)
            Console.WriteLine($"  {f.Kind} [{f.Members.Count}]: " +
                           string.Join(", ", f.Members.Select(m => Path.GetFileName(m.Info.FilePath))));

        await Assert.That(batch.Units.Count).IsEqualTo(33);
        await Assert.That(recall >= 0.90).IsTrue().Because($"T3 recall {recall:P1} < 90% (tp={tp}/{expectedPairs})");
        await Assert.That(precision >= 0.95).IsTrue().Because($"T3 precision {precision:P1} < 95% (fp={fp})");
        await Assert.That(families).Contains(f => f.Kind == CloneKind.GappedT3);

        var dtoUnits = batch.Units.Where(u => Group(u) == -1).ToList();
        await Assert.That(dtoUnits.Count).IsEqualTo(3);
        foreach (var u in dtoUnits)
        {
            await Assert.That(families).Contains(f => f.Kind == CloneKind.ShapeOnly && f.Members.Contains(u));
        }
        await Assert.That(logical).DoesNotContain(f => f.Members.Any(u => Group(u) == -1));
    }

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch { /* best effort */ }
    }
}
