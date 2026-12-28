using DupLens.Core;
using DupLens.Reporting;
using DupLens.Roslyn;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace DupLens.Tests.Unit;

/// <summary>Kinds of advice, their reasons, and the bounds of a fragment shared by different methods.</summary>
public sealed class RefactoringAdviceTests
{
    // Seven shared lines (4–10) worth moving; everything the scenarios need stays around them.
    private const string Shared = """
        var totals = new System.Collections.Generic.Dictionary<string, int>();
        foreach (var line in lines)
        {
          var parts = line.Split(';');
          if (parts.Length < 2 || parts[0].Length == 0) continue;
          totals[parts[0].Trim()] = totals.GetValueOrDefault(parts[0].Trim()) + parts[1].Length;
        }
        """;

    private static ExtractedUnit Unit(string method, string name, string project = "P", bool test = false)
    {
        var (model, node) = TestCompilation.Method("class C { static void Log(string s) { } static int Save(object o) => 1; static void Drop(int n) { }\n" + method + " }", name);
        var shape = ShapeNormalizer.Normalize(node, model);
        var (content, api, refs) = ContentAnalyzer.Analyze(node, model);
        var (behavior, sig) = BehaviorAnalyzer.Analyze((MethodDeclarationSyntax)node, model);
        var info = new UnitInfo($"/src/{name}.cs", project, "net10.0", "M:C." + name, UnitKind.Method, "C", name, 0, 100, 1, 40, shape.TokenCount, shape.StatementCount, test);
        return new ExtractedUnit(info, shape.RawTokenHash, shape.ShapeHash, shape.ShapeHashP, content, shape.Tokens, shape.SubtreeBag,
            Winnowing.Compute(shape.Tokens), api, refs, Behavior: behavior, BehaviorSig: sig);
    }

    private static string Method(string name, string before, string after, string body = Shared) =>
        $"int {name}(string[] lines)\n{{\n{before}\n{body}\n{after}\n}}";

    private static CloneFamily Family(CloneKind kind, params ExtractedUnit[] units) =>
        Recommendations.Rank([new CloneFamily(kind, units, 10, "", units.All(u => u.Info.IsTest))]).Single();

    [Test]
    public async Task DifferentBehavior_ShowsTheCommonFragment_AndStaysInformational()
    {
        var f = Family(CloneKind.BehaviorDivergent,
            Unit(Method("A", "Log(\"a\"); Drop(1); if (lines.Length > 9) Log(\"many\");", "Save(totals); return totals.Count;"), "A"),
            Unit(Method("B", "Drop(lines.Length);", "Log(\"b\"); return -totals.Count;"), "B"));
        await Assert.That(f.Advice!.Action).IsEqualTo(RefactoringAction.ExtractFragment);
        await Assert.That(f.Advice.Fragment!.Lines with { TokensMatched = 0 }).IsEqualTo(new FragmentPair(4, 10, 4, 10, 0));
        await Assert.That(f.Advice.Fragment.Outputs).IsEqualTo(1); // totals
        await Assert.That(string.Join(' ', f.Advice.Keep)).Contains("C.Save");
        await Assert.That(f.Review).IsEqualTo(ReviewLevel.Informational);
        await Assert.That(Baseline.IsLogical(f)).IsFalse();
        await Assert.That(ReportMessages.Advice(f)).Contains("lines 4–10 ≈ 4–10");
        await Assert.That(InformationalSummary.Of([f]).Single().WithFragment).HasSingleItem();
    }

    /// <summary>The same calls with other type arguments are a copy whose types become parameters.
    /// Registrations that share neither services nor implementations only look alike.</summary>
    [Test]
    public async Task SameCallsWithOtherTypes_AreACopy_UnrelatedRegistrationsAreNot()
    {
        const string types = """
            interface ISource; interface IFactory; interface IDriver<T>; interface IOne; interface ITwo; interface IThree;
            class Factory<T> : IFactory; class OrderSource; class OrderStep; class OrderDriver; class UserSource; class UserStep; class UserDriver;
            class One; class Two; class Three;
            class Services { public void Transient<S, T>() { } public void Single<S>(S s) { } public void Scoped<S, T>() { } }
            """;
        static string Register(string name) => $$"""
            public void {{name}}s(Services services)
            {
              services.Transient<ISource, {{name}}Source>();
              services.Single<IFactory>(new Factory<{{name}}Step>());
              services.Scoped<IDriver<ISource>, {{name}}Driver>();
            }
            """;
        const string other = """
            public void Others(Services services)
            {
              services.Transient<IOne, One>();
              services.Transient<ITwo, Two>();
              services.Scoped<IThree, Three>();
            }
            """;
        var units = new[] { "Order", "User" }.Select(n => Unit(types + Register(n), n + "s")).Append(Unit(types + other, "Others")).ToList();
        var family = Recommendations.Rank(DuplicateGrouper.Group(units, TestsMode.Include)).Single(Baseline.IsLogical);
        await Assert.That(family.Kind).IsEqualTo(CloneKind.GappedT3);
        await Assert.That(string.Join(' ', family.Members.Select(m => m.Info.Name).Order(StringComparer.Ordinal))).IsEqualTo("Orders Users");
        await Assert.That(family.Advice!.Action).IsEqualTo(RefactoringAction.Parameterize);
        await Assert.That(string.Join(' ', family.Advice.Keep)).Contains("OrderSource / UserSource");
    }

    [Test]
    public async Task DifferingOperation_SplitsTheFragment()
    {
        string other = Shared.Replace("+ parts[1].Length", "- parts[1].Length", StringComparison.Ordinal);
        var f = Family(CloneKind.BehaviorDivergent,
            Unit(Method("A", "Log(\"a\");", "return totals.Count;"), "A"), Unit(Method("B", "Log(\"b\");", "return totals.Count;", other), "B"));
        await Assert.That(f.Advice!.Fragment).IsNull();
        await Assert.That(f.Advice.Action).IsEqualTo(RefactoringAction.KeepSeparate);
    }

    [Test]
    public async Task EarlyReturn_CannotMoveWithTheFragment()
    {
        string returning = Shared.Replace(") continue;", ") return 0;", StringComparison.Ordinal);
        var a = Unit(Method("A", "Log(\"a\");", "Save(totals); return 1;", returning), "A");
        var b = Unit(Method("B", "Drop(1);", "Log(\"b\"); return 2;", returning), "B");
        await Assert.That(CommonFragment.Find(a, b)).IsNull();
        // Up to the end of both methods the return simply moves along.
        var c = Unit(Method("C", "Drop(1);", "return totals.Count;", returning), "C");
        var d = Unit(Method("D", "Log(\"d\");", "return totals.Count;", returning), "D");
        await Assert.That(CommonFragment.Find(c, d)!.Outputs).IsEqualTo(0);
    }

    [Test]
    public async Task RenamedVariables_MatchOnlyConsistently()
    {
        string renamed = Shared.Replace("totals", "sums", StringComparison.Ordinal).Replace("parts", "cells", StringComparison.Ordinal);
        var a = Unit(Method("A", "Log(\"a\");", "return totals.Count;"), "A");
        await Assert.That(CommonFragment.Find(a, Unit(Method("B", "int k = 1; Drop(k);", "return sums.Count;", renamed), "B"))).IsNotNull();
        string swapped = "int x = lines.Length; int y = 1;\nforeach (var line in lines)\n{\nif (line.Trim().Length > x && line.Contains(\"a\")) Drop(x);\nif (line.Trim().Length > y && line.Contains(\"b\")) Drop(y);\n}";
        var c = Unit(Method("C", "Log(\"c\");", "return 1;", swapped), "C");
        var d = Unit(Method("D", "Drop(5);", "return 2;", swapped.Replace("Drop(y)", "Drop(x)", StringComparison.Ordinal)), "D");
        await Assert.That(CommonFragment.Find(c, d)).IsNull();
    }

    [Test]
    public async Task DifferingName_BecomesAParameter()
    {
        var f = Family(CloneKind.GappedT3,
            Unit(Method("A", "Log(\"a\");", "Drop(totals.Count); return 1;"), "A"), Unit(Method("B", "Log(\"b\");", "Save(totals.Count); return 1;"), "B"));
        await Assert.That(f.Advice!.Action).IsEqualTo(RefactoringAction.Parameterize);
        await Assert.That(f.Advice.Keep).Contains("names Drop / Save");
    }

    [Test]
    [Arguments("P", true, RefactoringAction.ShareTestSetup)]
    [Arguments("P", false, RefactoringAction.ExtractMethod)]
    public async Task ExactCopies_DependOnTheContext(string projectB, bool test, RefactoringAction expected)
    {
        string body = Method("A", "Log(\"a\");", "return totals.Count;");
        var f = Family(CloneKind.ExactT1, Unit(body, "A", test: test), Unit(body.Replace("int A(", "int B(", StringComparison.Ordinal), "B", projectB, test));
        await Assert.That(f.Advice!.Action).IsEqualTo(expected);
        await Assert.That(f.Advice.Reason).IsNotEmpty();
    }

    /// <summary>A test that repeats the production method checks its own copy. A checker written on purpose has
    /// another name, and a fake shares only short lines with the class it replaces.</summary>
    [Test]
    [Arguments("Total", "OrderTests", true, RefactoringAction.CallProductionCode)]
    [Arguments("Expected", "OrderTests", true, RefactoringAction.KeepSeparate)]
    [Arguments("Total", "FakeOrders", false, RefactoringAction.KeepSeparate)]
    [Arguments("Total", "Orders", false, RefactoringAction.CallProductionCode)]
    public async Task CopyInATest_CallsProductionCode_UnlessItIsIndependent(string name, string type, bool big, RefactoringAction expected)
    {
        string body = big ? Method("Total", "Log(\"a\");", "return totals.Count;") : "int Total(string[] lines) { Drop(1); return lines.Length; }";
        var code = Unit(body, "Total");
        var test = Unit(body.Replace("int Total(", $"int {name}(", StringComparison.Ordinal), name, "P.Tests", test: true);
        test = test with { Info = test.Info with { FilePath = "/tests/Orders.cs" } };
        var f = Family(CloneKind.ExactT1, code with { Info = code.Info with { OwnerType = "App.Orders" } }, test with { Info = test.Info with { OwnerType = "App.Tests." + type } });
        await Assert.That(f.Advice!.Action).IsEqualTo(expected);
        await Assert.That(f.Review).IsEqualTo(ReviewLevel.Informational);
        // The same text may call other operations: then the test does something else.
        await Assert.That(Family(CloneKind.BehaviorDivergent, [.. f.Members]).Advice!.Action).IsEqualTo(RefactoringAction.KeepSeparate);
        // One file linked into both projects has no copy to remove.
        var linked = f.Members.Select(m => m with { Info = m.Info with { FilePath = "/src/Shared.cs" } });
        await Assert.That(Family(CloneKind.ExactT1, [.. linked]).Advice!.Action).IsEqualTo(RefactoringAction.KeepSeparate);
    }

    [Test]
    public async Task TestThatChangesTheCode_StaysSeparate()
    {
        string body = Method("Total", "Log(\"a\");", "return totals.Count;");
        var f = Family(CloneKind.GappedT3, Unit(body, "Total"), Unit(body.Replace("> 0", "> 1", StringComparison.Ordinal).Replace("Log(", "Save(", StringComparison.Ordinal), "Total", "P.Tests", test: true));
        await Assert.That(f.Advice!.Action).IsEqualTo(RefactoringAction.KeepSeparate);
    }

    /// <summary>A short method alone does not pay for a new reference, the whole copied type may.</summary>
    [Test]
    [Arguments("types", 140, RefactoringAction.ShareType)]
    [Arguments("types", 60, RefactoringAction.KeepSeparate)]
    [Arguments("other", 140, RefactoringAction.KeepSeparate)]
    public async Task ShortMethodOfACopiedType_IsJudgedByTheWholeType(string otherType, int tokens, RefactoringAction expected)
    {
        var method = Unit("int A(string[] lines) { Drop(1); return lines.Length; }", "A");
        ExtractedUnit Copy(string project, string type) =>
            method with { Info = method.Info with { ProjectName = project, FilePath = $"/src/{project}/A.cs", TokenCount = 60, StatementCount = 5 }, OwnerHash = TestUnits.H(type), OwnerTokens = tokens };
        var f = Recommendations.Rank([new CloneFamily(CloneKind.ExactT1, [Copy("P1", "types"), Copy("P2", otherType)], 10, "", false, Scope: RefactorScope.NewDependency)]).Single();
        await Assert.That(f.Advice!.Action).IsEqualTo(expected);
        await Assert.That(f.Review).IsEqualTo(ReviewLevel.Inspect);
        await Assert.That(f.Hint.Contains("as a whole", StringComparison.Ordinal)).IsEqualTo(expected == RefactoringAction.ShareType);
        var linked = f with { Members = [.. f.Members.Select(m => m with { Info = m.Info with { FilePath = "/src/Shared.cs" } })] };
        await Assert.That(Recommendations.Rank([linked]).Single().Advice!.Action).IsEqualTo(RefactoringAction.KeepSeparate);
    }

    [Test]
    public async Task ShortSimilarCode_StaysSeparate()
    {
        var f = Family(CloneKind.GappedT3, Unit("int A(string[] lines) { Drop(1); return lines.Length; }", "A"), Unit("int B(string[] lines) { Save(1); return lines.Length; }", "B"));
        await Assert.That(f.Advice!.Action).IsEqualTo(RefactoringAction.KeepSeparate);
    }
}
