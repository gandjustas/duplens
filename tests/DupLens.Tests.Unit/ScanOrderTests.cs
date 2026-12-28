using System.Text.Json;
using DupLens.Core;

namespace DupLens.Tests.Unit;

/// <summary>The cache, the loaders and the file system list methods in different orders. The report must not.</summary>
public sealed class ScanOrderTests
{
    private sealed class Source(IReadOnlyList<ExtractedUnit> units) : IUnitSource
    {
        public Task<UnitBatch> ExtractAsync(ScanOptions options, CancellationToken ct) => Task.FromResult(new UnitBatch(units, 1, 2, "", false, [], []));
    }

    private static List<ExtractedUnit> Units()
    {
        string[] stream = TestUnits.Stream(100, 1);
        ExtractedUnit At(string name, string project, int start, string[] tokens, string step)
        {
            var u = TestUnits.FromTokens(name, tokens);
            return u with
            {
                Info = u.Info with { ProjectName = project, FilePath = $"/src/{project}/{name[0]}.cs", SymbolKey = "M:" + name, StartOffset = start, EndOffset = start + 50 },
                Behavior = ["S|Call:Load", "S|Call:" + step],
            };
        }
        string[] gapped = [.. stream.Take(50), "x", "y", .. stream.Skip(50)];
        string[] other = TestUnits.Stream(90, 7);
        return
        [
            At("A1", "App", 0, stream, "Save"), At("A2", "App", 100, gapped, "Save"), At("B1", "Core", 0, stream, "Save"),
            At("B2", "Core", 100, gapped, "Drop"), At("C1", "Core", 0, other, "Send"), At("C2", "Core", 100, other, "Post"),
        ];
    }

    [Test]
    public async Task ShuffledMethods_GiveTheSameReport()
    {
        async Task<string> ReportAsync(IReadOnlyList<ExtractedUnit> units)
        {
            var result = await new Scanner(new Source(units)).RunAsync(new ScanOptions(Path.GetTempPath()), CancellationToken.None);
            return string.Join('\n', result.Families.Select(f => $"{f.Kind} {f.FamilyFingerprint.ToHex()} {f.Priority} {f.Hint} " +
                $"{string.Join(',', f.Members.Select(m => m.Info.SymbolKey))} {JsonSerializer.Serialize(f.Edges)} {JsonSerializer.Serialize(f.EvidencePair)}"));
        }
        var units = Units();
        string expected = await ReportAsync(units);
        await Assert.That(expected).Contains("BehaviorDivergent");
        var random = new Random(1);
        for (int run = 0; run < 20; run++)
            await Assert.That(await ReportAsync([.. units.OrderBy(_ => random.Next())])).IsEqualTo(expected);
    }
}
