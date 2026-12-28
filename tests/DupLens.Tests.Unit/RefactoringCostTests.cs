using DupLens.Core;

namespace DupLens.Tests.Unit;

/// <summary>Identical code is not enough for an Extract verdict: the price of uniting it counts too.</summary>
public sealed class RefactoringCostTests
{
    private static CloneFamily Copies(int tokens, string[] calls, string projectB = "P", string[]? behavior = null)
    {
        ExtractedUnit Copy(string name, string project)
        {
            var u = TestUnits.FromTokens(name, TestUnits.Stream(tokens, 1), project: project);
            return u with
            {
                Info = u.Info with { StatementCount = 5, OwnerType = "T" + name },
                ContentSig = TestUnits.H("same"), ShapeHash = TestUnits.H("same"), ShapeHashP = TestUnits.H("same"),
                Refs = [.. calls.Select(c => new SymbolRef(c, EdgeKind.Calls))], Behavior = [.. behavior ?? []],
            };
        }
        return Recommendations.Rank(DuplicateGrouper.Group([Copy("A", "P"), Copy("B", projectB)], TestsMode.Separate)).Single();
    }

    [Test]
    public async Task PlatformCallsOnly_StaysExtract()
    {
        var f = Copies(80, ["M:System.String.Trim", "M:System.Math.Max(System.Int32,System.Int32)", "M:App.Clock.Now"]);
        await Assert.That(f.Review).IsEqualTo(ReviewLevel.Extract);
        await Assert.That(f.Cost!.Dependencies.SequenceEqual(["M:App.Clock.Now"])).IsTrue();
        await Assert.That(f.Cost.Scope).IsEqualTo(RefactorScope.SameProject);
        await Assert.That(f.Cost.SharedTokens).IsEqualTo(80);
    }

    [Test]
    public async Task SeveralProjectOperations_NeedAReview()
    {
        var f = Copies(80, ["M:App.Orders.Load(System.Int32)~App.Order", "M:App.Access.Check"]);
        await Assert.That(f.Review).IsEqualTo(ReviewLevel.Inspect);
        await Assert.That(f.Hint).Contains("Orders.Load");
        await Assert.That(f.Evidence).IsNull();                       // similarity is untouched
        await Assert.That(f.ExactSubgroups!.Count).IsEqualTo(1);      // and so is the CI gate
    }

    [Test]
    [Arguments(80, ReviewLevel.Inspect)]
    [Arguments(120, ReviewLevel.Extract)]
    public async Task NewProjectDependency_HasToPayOff(int tokens, ReviewLevel expected)
    {
        var f = Copies(tokens, [], projectB: "Q");
        await Assert.That(f.Cost!.Scope).IsEqualTo(RefactorScope.NewDependency);
        await Assert.That(f.Review).IsEqualTo(expected);
    }

    [Test]
    public async Task Effects_CountDroppedResultsAndStateWrites()
    {
        var f = Copies(80, [], behavior: ["S|Await Call:F:this._db.Db.Save()", "S|F Assign C", "S|Decl LAssign Call:F:X.Get()", "S|If F:P0.A Then{S|Call:L0.List.Add(E)}", "S|Return L0"]);
        await Assert.That(f.Cost!.Effects).IsEqualTo(3);
    }
}
