using DupLens.Core;

namespace DupLens.Tests.Unit;

/// <summary>Similar neighbours alone do not make one family: most pairs in it have to be clones.</summary>
public sealed class FamilySplitterTests
{
    private static List<ExtractedUnit> Units(int count) =>
        [.. Enumerable.Range(0, count).Select(i => TestUnits.FromTokens("M" + i, TestUnits.Stream(40, 100 + i)))];

    private static string Split(List<ExtractedUnit> units, params (int A, int B, double Score)[] pairs)
    {
        var scores = pairs.ToDictionary(p => (p.A, p.B), p => p.Score);
        var parts = FamilySplitter.Split([.. Enumerable.Range(0, units.Count)], units,
            (a, b) => scores.GetValueOrDefault(a < b ? (a, b) : (b, a)));
        return string.Join(" | ", parts.Select(p => string.Join(",", p)));
    }

    [Test]
    public async Task Chain_IsCutWhereItIsWeakest()
    {
        // Two triangles joined by a single pair, which is the most similar one.
        await Assert.That(Split(Units(6), (0, 1, .9), (0, 2, .9), (1, 2, .9), (2, 3, .95), (3, 4, .9), (3, 5, .9), (4, 5, .9)))
            .IsEqualTo("0,1,2 | 3,4,5");
    }

    [Test]
    public async Task HalfOfThePairs_IsEnough()
    {
        await Assert.That(Split(Units(3), (0, 1, .9), (1, 2, .8))).IsEqualTo("0,1,2");
        await Assert.That(Split(Units(4), (0, 1, .9), (1, 2, .5), (2, 3, .8))).IsEqualTo("0,1 | 2,3");
    }

    [Test]
    public async Task LonelyMethod_StaysWithTheClosestPart()
    {
        // 6 resembles one method of three in each part, the second one more.
        await Assert.That(Split(Units(7), (0, 1, .9), (0, 2, .9), (1, 2, .9), (3, 4, .9), (3, 5, .9), (4, 5, .9), (2, 6, .5), (3, 6, .6)))
            .IsEqualTo("0,1,2 | 3,4,5,6");
    }

    /// <summary>Lonely methods look for a place among the parts, not among each other.</summary>
    [Test]
    public async Task LonelyMethods_DoNotFormAChainAgain()
    {
        (int, int, double)[] Triangle(int first) => [(first, first + 1, .9), (first, first + 2, .9), (first + 1, first + 2, .9)];
        // 6 resembles one method of each triangle, the first one more; 7 resembles only the second triangle.
        await Assert.That(Split(Units(8), [.. Triangle(0), .. Triangle(3), (0, 6, .5), (3, 7, .6), (4, 6, .4)]))
            .IsEqualTo("0,1,2,6 | 3,4,5,7");
    }

    [Test]
    public async Task ExactCopies_AreNeverSeparated()
    {
        var units = Units(4);
        var copy = units[0] with { Info = units[0].Info with { SymbolKey = "M:copy", Name = "copy", FilePath = "/copy.cs" } };
        units.Add(copy);
        // 0 and 4 are copies, although no pair says so.
        await Assert.That(Split(units, (0, 1, .5), (1, 4, .5), (2, 4, .9), (2, 3, .9))).IsEqualTo("0,1,4 | 2,3");
    }

    /// <summary>Every step of the chain edits another part of the body, so its ends are different methods.</summary>
    [Test]
    public async Task GroupedChain_LosesNoMethodAndKeepsMostPairsSimilar()
    {
        string[] Body(int step) => [.. Enumerable.Range(0, 120).Select(k => k / 8 < step ? $"n{k}" : $"t{k}")];
        var units = Enumerable.Range(0, 15).Select(i => TestUnits.FromTokens("M" + i, Body(i))).ToList();
        var families = DuplicateGrouper.Group(units, TestsMode.Separate).Where(Baseline.IsLogical).ToList();
        await Assert.That(families.Count).IsGreaterThan(1);
        await Assert.That(families.SelectMany(f => f.Members).Distinct().Count()).IsEqualTo(units.Count);
        await Assert.That(families.Sum(f => f.Members.Count)).IsEqualTo(units.Count);
        await Assert.That(families.All(f => f.UnverifiedPairs == 0)).IsTrue();
    }
}
