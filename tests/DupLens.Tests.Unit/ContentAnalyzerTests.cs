using System.Collections.Immutable;
using DupLens.Core;
using DupLens.Roslyn;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace DupLens.Tests.Unit;

public class ContentAnalyzerTests
{
    private static (Hash128 Sig, ImmutableArray<string> Api) Analyze(string source, string methodName)
    {
        var (model, node) = TestCompilation.Method(source, methodName);
        var (sig, api, _) = ContentAnalyzer.Analyze(node, model);
        return (sig, api);
    }

    [Test]
    public async Task RenamedClones_SameContentSig()
    {
        const string src = """
            class A { public decimal Sum(decimal[] xs) { decimal t = 0m; foreach (var x in xs) { t += x; } return System.Math.Round(t, 2); } }
            class B { public decimal Add(decimal[] vals) { decimal acc = 0m; foreach (var v in vals) { acc += v; } return System.Math.Round(acc, 2); } }
            """;
        await Assert.That(Analyze(src, "Add").Sig).IsEqualTo(Analyze(src, "Sum").Sig);
    }

    [Test]
    public async Task LiteralValueDifference_SameContentSig()
    {
        const string src = """
            class A { public decimal F(decimal x) { return x * 0.20m; } public decimal G(decimal x) { return x * 0.15m; } }
            """;
        await Assert.That(Analyze(src, "G").Sig).IsEqualTo(Analyze(src, "F").Sig);
    }

    [Test]
    public async Task VarVsExplicitType_SameContentSig()
    {
        const string src = """
            class A { public int F() { var x = 5; return x; } public int G() { int x = 5; return x; } }
            """;
        await Assert.That(Analyze(src, "G").Sig).IsEqualTo(Analyze(src, "F").Sig);
    }

    [Test]
    public async Task DecimalVsDouble_DifferentContentSig()
    {
        const string src = """
            class A { public decimal F(decimal x) { return x * 2m; } public double G(double x) { return x * 2d; } }
            """;
        await Assert.That(Analyze(src, "G").Sig).IsNotEqualTo(Analyze(src, "F").Sig);
    }

    [Test]
    public async Task ListAddVsHashSetAdd_DifferentContentSig()
    {
        const string src = """
            class A {
              public void F(System.Collections.Generic.List<int> s) { s.Add(1); }
              public void G(System.Collections.Generic.HashSet<int> s) { s.Add(1); }
            }
            """;
        await Assert.That(Analyze(src, "G").Sig).IsNotEqualTo(Analyze(src, "F").Sig);
    }

    [Test]
    public async Task ApiSet_ContainsResolvedCallee()
    {
        const string src = "class A { public decimal F(decimal x) { return System.Math.Round(x, 2); } }";
        var api = Analyze(src, "F").Api;
        await Assert.That(api).Contains(s => s.Contains("Math.Round"));
    }
}
