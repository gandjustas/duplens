using DupLens.Core;

namespace DupLens.Tests.Unit;

/// <summary>T3 compares every pair whose fingerprints allow it to pass the gates.</summary>
public sealed class T3CandidateTests
{
    private static bool SameFamily(IReadOnlyList<CloneFamily> families, ExtractedUnit a, ExtractedUnit b) =>
        families.Any(f => f.Kind != CloneKind.BehaviorDivergent && f.Members.Contains(a) && f.Members.Contains(b));

    /// <summary>Edited copies of a few bodies: some pairs pass the gates, many end next to them.</summary>
    private static List<ExtractedUnit> Samples(int seed)
    {
        var random = new Random(seed);
        return [.. Enumerable.Range(0, 70).Select(i =>
        {
            var tokens = TestUnits.Stream(40 + random.Next(30), random.Next(8) * 11).ToList();
            for (int edits = random.Next(9); edits > 0; edits--)
            {
                int at = random.Next(tokens.Count);
                if (random.Next(2) == 0) tokens.Insert(at, $"x{i}_{edits}");
                else tokens.RemoveAt(at);
            }
            return TestUnits.FromTokens("M" + i, [.. tokens]);
        })];
    }

    [Test]
    [Arguments("strict")]
    [Arguments("default")]
    [Arguments("lenient")]
    public async Task EveryPairThatPassesTheGates_IsACandidate(string name)
    {
        var profile = DetectionProfile.ByName(name)!;
        int passed = 0, rejected = 0;
        for (int seed = 0; seed < 6; seed++)
        {
            var units = Samples(seed);
            var candidates = new T3CandidateGenerator(units, GroupingLimits.Default, null).ByFingerprints(profile).ToHashSet();
            for (int a = 0; a < units.Count; a++)
                for (int b = a + 1; b < units.Count; b++)
                {
                    if (!PairVerifier.PassesT3Gate(PairVerifier.ComputeEvidence(units[a], units[b], profile), profile))
                    {
                        rejected++;
                        continue;
                    }
                    passed++;
                    await Assert.That(candidates.Contains((a, b))).IsTrue().Because($"seed {seed}: {units[a].Info.Name} and {units[b].Info.Name}");
                }
        }
        await Assert.That(passed).IsGreaterThan(50);
        await Assert.That(rejected).IsGreaterThan(100);
    }

    /// <summary>Fingerprints met in more than 128 methods used to be skipped without a warning.</summary>
    [Test]
    public async Task FrequentFingerprints_DoNotHideAPair()
    {
        string[] common = TestUnits.Stream(60, 1);
        // Both edited copies share only the common part, which 150 longer methods contain as well.
        ExtractedUnit Longer(int i) => TestUnits.FromTokens("Long" + i, [.. common, .. Enumerable.Range(0, 200).Select(k => $"u{i}_{k}")]);
        var small = TestUnits.FromTokens("Small", [.. common.Take(30), "gap1", .. common.Skip(30)]);
        var other = TestUnits.FromTokens("Other", [.. common.Take(45), "gap2", .. common.Skip(45)]);
        // No common subtrees, so only fingerprints can propose the pair.
        List<ExtractedUnit> units = [small with { SubtreeBag = [TestUnits.H("s1")] }, other with { SubtreeBag = [TestUnits.H("s2")] }, .. Enumerable.Range(0, 150).Select(Longer)];
        var evidence = PairVerifier.ComputeEvidence(units[0], units[1]);
        await Assert.That(evidence.Containment).IsGreaterThan(0.5);
        var profile = DetectionProfile.Default with { SubsetContainmentGate = 0.6 };
        await Assert.That(PairVerifier.PassesT3Gate(evidence, profile)).IsTrue();
        var warnings = new List<string>();
        await Assert.That(SameFamily(DuplicateGrouper.Group(units, TestsMode.Separate, profile, warnings: warnings), units[0], units[1])).IsTrue();
        await Assert.That(warnings).IsEmpty();
    }

    [Test]
    public async Task RankedSets_CountRepeatedElements()
    {
        int[][] sets = RankedSets.Rank<string>([["a", "a", "b"], ["a", "b", "b"], []], StringComparer.Ordinal);
        await Assert.That(RankedSets.Common(sets[0], sets[1])).IsEqualTo(2);
        await Assert.That(RankedSets.Jaccard(sets[0], sets[1])).IsEqualTo(0.5);
        await Assert.That(RankedSets.Jaccard(sets[0], sets[2])).IsEqualTo(0);
    }
}
