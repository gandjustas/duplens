using System.Collections.Immutable;
using DupLens.Core;

namespace DupLens.Tests.Unit;

public class WinnowingTests
{
    private static ImmutableArray<NormToken> Tokens(params string[] texts) =>
        texts.Select((t, i) => new NormToken((ushort)(i % 3), t, i)).ToImmutableArray();

    [Test]
    public async Task IdenticalStreams_ProduceIdenticalFingerprints()
    {
        var t = Tokens("a", "b", "c", "d", "e", "f", "g", "h", "i", "j");
        await Assert.That(Winnowing.Compute(t).SequenceEqual(Winnowing.Compute(t))).IsTrue();
    }

    [Test]
    public async Task ShortStream_BelowK_ProducesNothing()
    {
        await Assert.That(Winnowing.Compute(Tokens("a", "b", "c"))).IsEmpty();
    }

    [Test]
    public async Task Density_IsBoundedByTwoOverWPlusOne()
    {
        var rng = new Random(123);
        var texts = Enumerable.Range(0, 200).Select(_ => rng.Next(50).ToString(System.Globalization.CultureInfo.InvariantCulture)).ToArray();
        var fps = Winnowing.Compute(Tokens(texts));
        int windows = texts.Length - Detection.WinnowK + 1 - Detection.WinnowW + 1;
        await Assert.That(fps.Length <= 2.0 * windows / (Detection.WinnowW + 1) + 1).IsTrue().Because($"density too high: {fps.Length} fps for {windows} windows");
    }

    [Test]
    public async Task GappedStream_SharesMostFingerprints()
    {
        var rng = new Random(7);
        var a = Enumerable.Range(0, 100).Select(_ => rng.Next(1000).ToString(System.Globalization.CultureInfo.InvariantCulture)).ToArray();
        var b = a.Take(50).Concat(new[] { "x", "y", "z" }).Concat(a.Skip(50)).ToArray();
        var fa = new HashSet<ulong>(Winnowing.Compute(Tokens(a)).Select(f => f.Hash));
        var fb = new HashSet<ulong>(Winnowing.Compute(Tokens(b)).Select(f => f.Hash));
        double jaccard = fa.Intersect(fb).Count() / (double)fa.Union(fb).Count();
        await Assert.That(jaccard > 0.7).IsTrue().Because($"expected high overlap after small insertion, got {jaccard:F2}");
    }

    [Test]
    public async Task Positions_AreWithinStream()
    {
        var t = Tokens(Enumerable.Range(0, 40).Select(i => i.ToString(System.Globalization.CultureInfo.InvariantCulture)).ToArray());
        foreach (var fp in Winnowing.Compute(t))
            await Assert.That(fp.Pos).IsBetween(0, t.Length - Detection.WinnowK);
    }
}
