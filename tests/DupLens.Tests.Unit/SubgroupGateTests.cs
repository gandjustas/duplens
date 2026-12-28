using DupLens.Core;
using DupLens.Reporting;

namespace DupLens.Tests.Unit;

/// <summary>CI gate must assess exact subgroups independently of weaker family members
/// (review-30af755: a weak third method unblocked a confirmed exact pair).</summary>
[Arguments(BaselineFile.Current)]
[Arguments(BaselineFile.Legacy)]
public sealed class SubgroupGateTests(string schema) : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "duplens-subgroup-" + Guid.NewGuid().ToString("N"));
    private static readonly string[] S1 = TestUnits.Stream(80, 1);

    private static readonly ExtractedUnit A = TestUnits.FromTokens("A", S1);
    private static ExtractedUnit Copy(string symbol) => A with { Info = A.Info with { SymbolKey = symbol, Name = symbol } };

    private static ExtractedUnit Weak(string symbol)
    {
        string[] tokens = [.. S1.Take(40), "Console", "WriteLine", "total", .. S1.Skip(40)];
        var w = TestUnits.FromTokens(symbol, tokens);
        return w with
        {
            Info = w.Info with { SymbolKey = symbol, Name = symbol },
            Refs = [new SymbolRef("M:System.Console.WriteLine(System.String)", EdgeKind.Calls)]
        };
    }

    private static CloneFamily Family(CloneKind kind, bool isTest, params ExtractedUnit[] members) =>
        new(kind, members, 1, "", isTest);

    private Task<string> BaselineAsync(params CloneFamily[] families) => BaselineFile.WriteAsync(_dir, schema, families);

    private static CloneFamily Compare(string baseline, CloneFamily family) =>
        FamilyComparison.Compare(baseline, Recommendations.Rank([family])).Single();

    [Test]
    public async Task EmptyBaseline_WeakThirdMember_StillBlocksExactPair()
    {
        string empty = await BaselineAsync();
        var f = Compare(empty, Family(CloneKind.RenamedT2, false, Copy("A"), Copy("B"), Weak("W")));

        await Assert.That(f.Change).IsEqualTo(FamilyChange.New);
        await Assert.That(f.Review).IsEqualTo(ReviewLevel.Inspect);          // whole-family verdict stays cautious
        await Assert.That(f.BlocksNewCode).IsTrue();                        // …but the exact pair blocks on its own
        var sg = f.ExactSubgroups!.Single();
        await Assert.That(sg.Blocks).IsTrue();
        await Assert.That(sg.Members!.SequenceEqual(["P · A", "P · B"])).IsTrue();
        await Assert.That(f.Hint).Contains("Exact copies inside the group");
    }

    [Test]
    public async Task KnownPair_WeakAddition_DoesNotBlock()
    {
        string baseline = await BaselineAsync(Family(CloneKind.RenamedT2, false, Copy("A"), Copy("B")));
        var f = Compare(baseline, Family(CloneKind.RenamedT2, false, Copy("A"), Copy("B"), Weak("W")));

        await Assert.That(f.Change).IsEqualTo(FamilyChange.Expanded);
        await Assert.That(f.BlocksNewCode).IsFalse();
        await Assert.That(f.ExactSubgroups!.Single().Blocks).IsFalse();
        await Assert.That(await Assert.That(f.AddedMembers!).HasSingleItem()).IsEqualTo("P · W");
    }

    [Test]
    public async Task KnownPair_ExactAddition_Blocks()
    {
        string baseline = await BaselineAsync(Family(CloneKind.RenamedT2, false, Copy("A"), Copy("B")));
        var f = Compare(baseline, Family(CloneKind.RenamedT2, false, Copy("A"), Copy("B"), Copy("C")));

        await Assert.That(f.Change).IsEqualTo(FamilyChange.Expanded);
        await Assert.That(f.BlocksNewCode).IsTrue();
        var sg = f.ExactSubgroups!.Single();
        await Assert.That(sg.Blocks).IsTrue();
        await Assert.That(sg.Members).Contains("P · C");
    }

    [Test]
    public async Task T3Family_HidingExactCopies_Blocks()
    {
        string empty = await BaselineAsync();
        var f = Compare(empty, Family(CloneKind.GappedT3, false, Copy("A"), Copy("B"), Weak("W")));
        await Assert.That(f.BlocksNewCode).IsTrue();
    }

    [Test]
    public async Task TestFamily_ExactSubgroup_DoesNotBlock()
    {
        string empty = await BaselineAsync();
        var ranked = Recommendations.Rank([Family(CloneKind.RenamedT2, true, Copy("A"), Copy("B"), Weak("W"))]).Single();
        await Assert.That(ranked.ExactSubgroups).IsNull();
        var f = Compare(empty, Family(CloneKind.RenamedT2, true, Copy("A"), Copy("B"), Weak("W")));
        await Assert.That(f.Change).IsEqualTo(FamilyChange.New);
        await Assert.That(f.BlocksNewCode).IsFalse();
    }

    [Test]
    public async Task MixedFamily_StaysInformational_WithoutSubgroups()
    {
        string empty = await BaselineAsync();
        var testCopy = Weak("W") with { Info = Weak("W").Info with { IsTest = true } };
        var f = Compare(empty, Family(CloneKind.RenamedT2, false, Copy("A"), Copy("B"), testCopy));
        await Assert.That(f.Review).IsEqualTo(ReviewLevel.Informational);
        await Assert.That(f.ExactSubgroups).IsNull();
        await Assert.That(f.BlocksNewCode).IsFalse();
    }

    [Test]
    public async Task SameShape_DifferentCalls_NoExactSubgroup()
    {
        string empty = await BaselineAsync();
        var scalar = Copy("A") with { Refs = [new SymbolRef("M:Db.ExecuteScalar", EdgeKind.Calls)] };
        var nonQuery = Copy("B") with { Refs = [new SymbolRef("M:Db.ExecuteNonQuery", EdgeKind.Calls)] };
        var f = Compare(empty, Family(CloneKind.GappedT3, false, scalar, nonQuery));
        await Assert.That(f.ExactSubgroups).IsNull();
        await Assert.That(f.Review).IsEqualTo(ReviewLevel.Inspect);
        await Assert.That(f.BlocksNewCode).IsFalse();
    }

    // review-38a44d6 transitions: the exact relationship itself can be new while the family is Existing.

    [Test]
    public async Task WeakPair_BecomesExact_Blocks()
    {
        string baseline = await BaselineAsync(Family(CloneKind.GappedT3, false, Copy("A"), Weak("B")));
        var f = Compare(baseline, Family(CloneKind.RenamedT2, false, Copy("A"), Copy("B")));
        await Assert.That(f.Change).IsEqualTo(FamilyChange.Existing);
        await Assert.That(f.BlocksNewCode).IsTrue();
        await Assert.That(f.ExactSubgroups!.Single().Blocks).IsTrue();
    }

    [Test]
    public async Task KnownExactPairPlusWeak_AllBecomeExact_Blocks()
    {
        string baseline = await BaselineAsync(Family(CloneKind.RenamedT2, false, Copy("A"), Copy("B"), Weak("W")));
        var f = Compare(baseline, Family(CloneKind.RenamedT2, false, Copy("A"), Copy("B"), Copy("W")));
        await Assert.That(f.Change).IsEqualTo(FamilyChange.Existing);
        await Assert.That(f.BlocksNewCode).IsTrue();
        await Assert.That(f.ExactSubgroups!.Single().Blocks).IsTrue();
    }

    [Test]
    public async Task BodyEdit_BothMembers_StillEquivalent_DoesNotBlock()
    {
        string baseline = await BaselineAsync(Family(CloneKind.RenamedT2, false, Copy("A"), Copy("B")));
        var a2 = TestUnits.FromTokens("A", TestUnits.Stream(80, 7));
        ExtractedUnit Copy2(string symbol) => a2 with { Info = a2.Info with { SymbolKey = symbol, Name = symbol } };
        var f = Compare(baseline, Family(CloneKind.RenamedT2, false, Copy2("A"), Copy2("B")));
        await Assert.That(f.Change).IsEqualTo(FamilyChange.Existing);
        await Assert.That(f.BlocksNewCode).IsFalse();
    }

    [Test]
    public async Task RenamedExactPair_DoesNotBlock()
    {
        string baseline = await BaselineAsync(Family(CloneKind.RenamedT2, false, Copy("A"), Copy("B")));
        var f = Compare(baseline, Family(CloneKind.RenamedT2, false, Copy("A"), Copy("RenamedB")));
        await Assert.That(f.Change).IsEqualTo(FamilyChange.Existing);
        await Assert.That(f.BlocksNewCode).IsFalse();
    }

    [Test]
    public async Task OldBaseline_WithoutExactSubgroups_ReconstructedFromMembers()
    {
        string baseline = await BaselineAsync(Family(CloneKind.RenamedT2, false, Copy("A"), Copy("B"), Weak("W")));
        var node = System.Text.Json.Nodes.JsonNode.Parse(await File.ReadAllTextAsync(baseline))!;
        foreach (var fam in node["result"]!["families"]!.AsArray())
            fam!.AsObject().Remove("exactSubgroups");
        await File.WriteAllTextAsync(baseline, node.ToJsonString());

        var known = Compare(baseline, Family(CloneKind.RenamedT2, false, Copy("A"), Copy("B"), Weak("W")));
        await Assert.That(known.BlocksNewCode).IsFalse();
        var grown = Compare(baseline, Family(CloneKind.RenamedT2, false, Copy("A"), Copy("B"), Copy("W")));
        await Assert.That(grown.BlocksNewCode).IsTrue();
    }

    [Test]
    public async Task MemberLabels_DisambiguateCollisions()
    {
        await Assert.That(MemberLabels.Format(["P · M:Ns.Util.Run()"])!.SequenceEqual(["Run"])).IsTrue();
        await Assert.That(MemberLabels.Format(["P · M:Ns1.Util.Short()", "P · M:Ns2.Other.Short()"])!.SequenceEqual(["Util.Short", "Other.Short"])).IsTrue();
        await Assert.That(MemberLabels.Format(["P1 · M:Ns.Util.Short()", "P2 · M:Ns.Util.Short()"])!.SequenceEqual(["Util.Short (P1)", "Util.Short (P2)"])).IsTrue();
    }

    [Test]
    public async Task MemberLabels_SameFileOverloads_SeparatedByLine()
    {
        var u1 = TestUnits.FromTokens("M", S1, file: "/src/X.cs", startLine: 10);
        u1 = u1 with { Info = u1.Info with { SymbolKey = "M:Ns.T.M(System.String)" } };
        var u2 = u1 with { Info = u1.Info with { SymbolKey = "M:Ns.T.M(System.Int32)", StartLine = 40 } };
        var labels = MemberLabels.Format(["P · M:Ns.T.M(System.String)", "P · M:Ns.T.M(System.Int32)"], [u1, u2]);
        await Assert.That(labels!.SequenceEqual(["T.M (X.cs:10)", "T.M (X.cs:40)"])).IsTrue();
    }

    [Test]
    public async Task GappedFamily_CarriesEvidencePair()
    {
        string[] baseTokens = TestUnits.Stream(100, 1);
        string[] gapped = [.. baseTokens.Take(50), "zz", "yy", .. baseTokens.Skip(50)];
        var a = TestUnits.FromTokens("a", baseTokens);
        var b = TestUnits.FromTokens("b", gapped);
        var f = DuplicateGrouper.Group([a, b], TestsMode.Separate).Single();
        await Assert.That(f.Kind).IsEqualTo(CloneKind.GappedT3);
        await Assert.That(f.EvidencePair).IsNotNull();
        await Assert.That(f.EvidencePair!.A).IsEqualTo("P · M:a");
        await Assert.That(f.EvidencePair.B).IsEqualTo("P · M:b");
    }

    public void Dispose()
    {
        GC.SuppressFinalize(this);
        try { Directory.Delete(_dir, recursive: true); } catch { /* best effort */ }
    }
}
