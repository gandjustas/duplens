using DupLens.Core;

namespace DupLens.Tests.Unit;

public class MinHashLshTests
{
    private static HashSet<Hash128> Set(params ulong[] xs) => xs.Select(x => new Hash128(x, 0)).ToHashSet();

    private static double EstimatedJaccard(ulong[] a, ulong[] b) =>
        a.Zip(b).Count(p => p.First == p.Second) / (double)a.Length;

    [Test]
    public async Task IdenticalSets_IdenticalSignatures()
    {
        var s = Set(1, 2, 3, 4, 5);
        await Assert.That(MinHashLsh.Signature(s).SequenceEqual(MinHashLsh.Signature(s))).IsTrue();
    }

    [Test]
    public async Task SignatureApproximatesJaccard()
    {
        var a = Set(Enumerable.Range(0, 100).Select(i => (ulong)i).ToArray());
        var b = Set(Enumerable.Range(20, 100).Select(i => (ulong)i).ToArray()); // overlap 80/120 ≈ 0.667
        double est = EstimatedJaccard(MinHashLsh.Signature(a), MinHashLsh.Signature(b));
        await Assert.That(est).IsBetween(0.55, 0.78);
    }

    [Test]
    public async Task EmptySet_AllMaxSignature()
    {
        foreach (var v in MinHashLsh.Signature([]))
        {
            await Assert.That(v).IsEqualTo(ulong.MaxValue);
        }
    }

    [Test]
    public async Task SimilarSets_AreCandidates_DisjointSetsAreNot()
    {
        var rng = new Random(42);
        var shared = Enumerable.Range(0, 80).Select(i => (ulong)i).ToArray();
        var a = Set(shared.Concat(Enumerable.Range(1000, 20).Select(i => (ulong)i)).ToArray());
        var b = Set(shared.Concat(Enumerable.Range(2000, 20).Select(i => (ulong)i)).ToArray());
        // two clearly disjoint random sets
        var c = Set(Enumerable.Range(5000, 100).Select(_ => (ulong)rng.Next()).ToArray());
        var d = Set(Enumerable.Range(6000, 100).Select(_ => (ulong)rng.Next()).ToArray());

        var sigs = new List<ulong[]> { MinHashLsh.Signature(a), MinHashLsh.Signature(b), MinHashLsh.Signature(c), MinHashLsh.Signature(d) };
        var pairs = MinHashLsh.CandidatePairs(sigs);
        await Assert.That(pairs).Contains((0, 1));
        await Assert.That(pairs).DoesNotContain((2, 3));
    }
}
