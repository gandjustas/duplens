using DupLens.Core;

namespace DupLens.Tests.Unit;

public class FrameworkTemplateTests
{
    private static readonly string[] S = TestUnits.Stream(40, 1);

    [Test]
    public async Task FrameworkTemplateOverrides_ReclassifiedAsInformational()
    {
        var a = TestUnits.FromTokens("a", S) with { IsFrameworkTemplate = true };
        var b = TestUnits.FromTokens("b", S) with { IsFrameworkTemplate = true };
        var f = DuplicateGrouper.Group([a, b], TestsMode.Include).Single();
        await Assert.That(f.Kind).IsEqualTo(CloneKind.FrameworkTemplate);
        await Assert.That(Baseline.IsLogical(f)).IsFalse();
    }

    [Test]
    public async Task NonTemplateCopies_StayLogical()
    {
        var a = TestUnits.FromTokens("a", S);
        var b = TestUnits.FromTokens("b", S);
        var f = DuplicateGrouper.Group([a, b], TestsMode.Include).Single();
        await Assert.That(f.Kind).IsNotEqualTo(CloneKind.FrameworkTemplate);
        await Assert.That(Baseline.IsLogical(f)).IsTrue();
    }

    [Test]
    public async Task MixedTemplateAndNormal_NotReclassified()
    {
        var a = TestUnits.FromTokens("a", S) with { IsFrameworkTemplate = true };
        var b = TestUnits.FromTokens("b", S); // not a template
        var f = DuplicateGrouper.Group([a, b], TestsMode.Include).Single();
        await Assert.That(f.Kind).IsNotEqualTo(CloneKind.FrameworkTemplate);
    }
}
