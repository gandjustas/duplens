using DupLens.Core;

namespace DupLens.Tests.Unit;

public class PairVerifierTests
{
    private static readonly string[] Base = TestUnits.Stream(100, 1);

    [Test]
    public async Task IdenticalStreams_MaxEvidence_PassesGate()
    {
        var a = TestUnits.FromTokens("a", Base);
        var b = TestUnits.FromTokens("b", Base);
        var e = PairVerifier.ComputeEvidence(a, b);
        await Assert.That(Math.Round(e.Struct, 3)).IsEqualTo(1.0);
        await Assert.That(Math.Round(e.Token, 3)).IsEqualTo(1.0);
        await Assert.That(Math.Round(e.Containment, 3)).IsEqualTo(1.0);
        await Assert.That(PairVerifier.PassesT3Gate(e)).IsTrue();
    }

    [Test]
    public async Task SmallInsertion_StillPassesGate()
    {
        var b = Base.Take(50).Concat(new[] { "zz", "yy" }).Concat(Base.Skip(50)).ToArray();
        var e = PairVerifier.ComputeEvidence(TestUnits.FromTokens("a", Base), TestUnits.FromTokens("b", b));
        await Assert.That(PairVerifier.PassesT3Gate(e)).IsTrue().Because($"S{e.Struct:F2} T{e.Token:F2} C{e.Containment:F2}");
    }

    [Test]
    public async Task UnrelatedStreams_FailGate()
    {
        var a = Enumerable.Range(0, 100).Select(i => i.ToString(System.Globalization.CultureInfo.InvariantCulture)).ToArray();
        var b = Enumerable.Range(1000, 100).Select(i => i.ToString(System.Globalization.CultureInfo.InvariantCulture)).ToArray();
        var e = PairVerifier.ComputeEvidence(TestUnits.FromTokens("a", a), TestUnits.FromTokens("b", b));
        await Assert.That(PairVerifier.PassesT3Gate(e)).IsFalse();
    }

    [Test]
    public async Task Subset_AcceptedByContainmentRule()
    {
        var b = Base.Take(60).ToArray();
        var e = PairVerifier.ComputeEvidence(TestUnits.FromTokens("a", Base), TestUnits.FromTokens("b", b));
        await Assert.That(e.Containment >= Detection.SubsetContainmentGate).IsTrue();
        await Assert.That(PairVerifier.PassesT3Gate(e)).IsTrue();
    }

    [Test]
    public async Task MergeFragments_MapsLineOffsets()
    {
        var a = TestUnits.FromTokens("a", Base, startLine: 1);
        var b = TestUnits.FromTokens("b", Base, startLine: 10);
        var fragments = PairVerifier.MergeFragments(a, b);
        await Assert.That(fragments).IsNotEmpty();
        await Assert.That(fragments[0].StartLineA).IsEqualTo(1);
        await Assert.That(fragments[0].StartLineB).IsEqualTo(10);
        await Assert.That(fragments.Sum(f => f.TokensMatched) >= Base.Length / 2).IsTrue();
    }

    [Test]
    public async Task OverlapsInSameFile_DetectsNestedUnits()
    {
        var a = TestUnits.FromTokens("a", Base, file: "/src/X.cs");
        var b = TestUnits.FromTokens("b", Base, file: "/src/X.cs");
        await Assert.That(PairVerifier.OverlapsInSameFile(a, b)).IsTrue();
        var c = TestUnits.FromTokens("c", Base, file: "/src/Y.cs");
        await Assert.That(PairVerifier.OverlapsInSameFile(a, c)).IsFalse();
    }
}
