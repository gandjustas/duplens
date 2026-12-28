using DupLens.Core;

namespace DupLens.Tests.Unit;

public class SharedFileTests
{
    private static readonly string[] S = TestUnits.Stream(60, 1);

    private static ExtractedUnit At(string name, string project, string file, int start)
    {
        var u = TestUnits.FromTokens(name, S, project: project);
        return u with { Info = u.Info with { FilePath = file, StartOffset = start, EndOffset = start + 240 } };
    }

    [Test]
    public async Task SamePhysicalMethodAcrossProjects_IsSharedFile()
    {
        // One physical file+span compiled into two projects (Compile Include … Link): identical hashes,
        // same file/span, different project → not a clone.
        var a = TestUnits.FromTokens("a", S, project: "ProjA");
        a = a with { Info = a.Info with { FilePath = "/src/Shared.cs", StartOffset = 0, EndOffset = 240 } };
        var b = a with { Info = a.Info with { ProjectName = "ProjB" } };
        var f = DuplicateGrouper.Group([a, b], TestsMode.Include).Single();
        await Assert.That(f.Kind).IsEqualTo(CloneKind.SharedFile);
        await Assert.That(Baseline.IsLogical(f)).IsFalse();
    }

    [Test]
    public async Task DifferentMethodsInSameFile_AreRealClone_NotSharedFile()
    {
        // Two distinct methods (different spans) in one file → genuine intra-file clone, not a linked file.
        var a = At("a", "Proj", "/src/X.cs", 0);
        var b = At("b", "Proj", "/src/X.cs", 300);
        var f = DuplicateGrouper.Group([a, b], TestsMode.Include).Single();
        await Assert.That(f.Kind).IsNotEqualTo(CloneKind.SharedFile);
        await Assert.That(Baseline.IsLogical(f)).IsTrue();
    }

    [Test]
    public async Task SameMethodDifferentFiles_IsRealClone_NotSharedFile()
    {
        // Same method signature in two different physical files → genuine cross-project clone.
        var a = At("a", "ProjA", "/src/A.cs", 0);
        var b = At("b", "ProjB", "/src/B.cs", 0);
        var f = DuplicateGrouper.Group([a, b], TestsMode.Include).Single();
        await Assert.That(f.Kind).IsNotEqualTo(CloneKind.SharedFile);
    }
}
