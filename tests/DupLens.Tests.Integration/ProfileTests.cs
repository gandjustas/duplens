using DupLens.Core;
using DupLens.Roslyn;

namespace DupLens.Tests.Integration;

public sealed class ProfileTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "duplens-profile-" + Guid.NewGuid().ToString("N"));

    [Test]
    public async Task Profiles_MonotoneLogicalPairs_DefaultStillFindsT3()
    {
        SyntheticCorpus.Generate(_dir);
        var opts = new ScanOptions(Path.Combine(_dir, "T3Corp.csproj"));
        var batch = await new RoslynUnitSource().ExtractAsync(opts, CancellationToken.None);

        static int LogicalPairs(IReadOnlyList<CloneFamily> families) =>
            families.Where(Baseline.IsLogical).Sum(f => f.Members.Count * (f.Members.Count - 1) / 2);

        var strict = DuplicateGrouper.Group(batch.Units, TestsMode.Separate, DetectionProfile.Strict);
        var def = DuplicateGrouper.Group(batch.Units, TestsMode.Separate, DetectionProfile.Default);
        var lenient = DuplicateGrouper.Group(batch.Units, TestsMode.Separate, DetectionProfile.Lenient);

        await Assert.That(LogicalPairs(strict) <= LogicalPairs(def)).IsTrue().Because($"strict {LogicalPairs(strict)} > default {LogicalPairs(def)}");
        await Assert.That(LogicalPairs(def) <= LogicalPairs(lenient)).IsTrue().Because($"default {LogicalPairs(def)} > lenient {LogicalPairs(lenient)}");
        await Assert.That(def).Contains(f => f.Kind == CloneKind.GappedT3);
    }

    [Test]
    public async Task Scanner_ThreadsProfile_FromScanOptions()
    {
        SyntheticCorpus.Generate(_dir);
        var impossibleGates = DetectionProfile.Default with
        {
            T3TokenGate = 1.01,
            T3StructGate = 1.01,
            SubsetContainmentGate = 1.01,
            SubsetTokenGate = 1.01,
        };
        var opts = new ScanOptions(Path.Combine(_dir, "T3Corp.csproj"), Profile: impossibleGates);
        var result = await new Scanner(new RoslynUnitSource()).RunAsync(opts, CancellationToken.None);
        await Assert.That(result.Families).DoesNotContain(f => f.Kind == CloneKind.GappedT3);
    }

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch { /* best effort */ }
    }
}
