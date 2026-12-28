using DupLens.Roslyn;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace DupLens.Tests.Unit;

public class NormalizerTests
{
    private static NormalizedShape Norm(string source, string methodName)
    {
        var (model, node) = TestCompilation.Method(source, methodName);
        return ShapeNormalizer.Normalize(node, model);
    }

    private const string RenamedPair = """
        class A { public int Sum(int[] numbers) { int total = 0; foreach (var n in numbers) { total += n; } return total; } }
        class B { public int Add(int[] values) { int result = 0; foreach (var v in values) { result += v; } return result; } }
        """;

    [Test]
    public async Task RenamedLocals_And_MethodName_ProduceSameShape()
    {
        var a = Norm(RenamedPair, "Sum");
        var b = Norm(RenamedPair, "Add");
        await Assert.That(b.ShapeHash).IsEqualTo(a.ShapeHash);
        await Assert.That(b.ShapeHashP).IsEqualTo(a.ShapeHashP);
        await Assert.That(b.RawTokenHash).IsNotEqualTo(a.RawTokenHash);
    }

    [Test]
    public async Task IdenticalCode_ProducesSameRawHash_TriviaIgnored()
    {
        const string src = """
            class A { public int F(int x) { int y = x + 1; return y; } }
            class B {
                public int F(int x)
                {
                    // a comment
                    int y = x + 1;   /* another */
                    return y;
                }
            }
            """;
        var nodes = (await CSharpSyntaxTree.ParseText(src).GetRootAsync()).DescendantNodes()
            .OfType<MethodDeclarationSyntax>().ToList();
        await Assert.That(nodes.Count).IsEqualTo(2);
        await Assert.That(MerkleHasher.HashTokenStream(nodes[1])).IsEqualTo(MerkleHasher.HashTokenStream(nodes[0]));
    }

    [Test]
    public async Task LiteralDifference_ChangesShape_ButNotShapeP()
    {
        const string src = """
            class A {
              public decimal Std(decimal amount) { decimal rate = 0.20m; decimal d = amount * rate; return amount - d; }
              public decimal Vip(decimal amount) { decimal rate = 0.15m; decimal d = amount * rate; return amount - d; }
            }
            """;
        var a = Norm(src, "Std");
        var b = Norm(src, "Vip");
        await Assert.That(b.ShapeHash).IsNotEqualTo(a.ShapeHash);
        await Assert.That(b.ShapeHashP).IsEqualTo(a.ShapeHashP);
    }

    [Test]
    public async Task DifferentLogic_ProducesDifferentShapes()
    {
        const string src = """
            class A {
              public int Sum(int[] xs) { int t = 0; foreach (var x in xs) { t += x; } return t; }
              public int Mul(int[] xs) { int t = 1; foreach (var x in xs) { t *= x; } return t; }
            }
            """;
        var a = Norm(src, "Sum");
        var b = Norm(src, "Mul");
        await Assert.That(b.ShapeHash).IsNotEqualTo(a.ShapeHash);
        await Assert.That(b.ShapeHashP).IsNotEqualTo(a.ShapeHashP);
    }

    [Test]
    public async Task ExpressionBody_MatchesBlockBody()
    {
        const string src = """
            class A {
              public int Twice(int x) => x * 2;
              public int TwiceBlock(int x) { return x * 2; }
            }
            """;
        var a = Norm(src, "Twice");
        var b = Norm(src, "TwiceBlock");
        await Assert.That(b.ShapeHash).IsEqualTo(a.ShapeHash);
    }

    [Test]
    public async Task CommentsAndWhitespace_DoNotAffectShape()
    {
        const string src = """
            class A {
              public int F(int x) { int y = x + 1; return y; }
              public int G(int x)
              {
                  // a comment
                  int y = x + 1;   /* another */
                  return y;
              }
            }
            """;
        var a = Norm(src, "F");
        var b = Norm(src, "G");
        await Assert.That(b.ShapeHash).IsEqualTo(a.ShapeHash);
        // raw hash keeps identifiers: different method names → different raw hash (T1 requires same names)
        await Assert.That(b.RawTokenHash).IsNotEqualTo(a.RawTokenHash);
    }

    [Test]
    public async Task VarVsExplicitType_DifferentShape_DocumentedTradeoff()
    {
        // M0 keeps shape purely syntactic: `var` is NOT canonicalized to the resolved type.
        const string src = """
            class A {
              public int F() { var x = 5; return x; }
              public int G() { int x = 5; return x; }
            }
            """;
        var a = Norm(src, "F");
        var b = Norm(src, "G");
        await Assert.That(b.ShapeHash).IsNotEqualTo(a.ShapeHash);
    }

    [Test]
    public async Task RecursiveSelfCall_NormalizedToSelf()
    {
        const string src = """
            class A {
              public int Fact(int n) { if (n <= 1) { return 1; } return n * Fact(n - 1); }
              public int Factorial(int k) { if (k <= 1) { return 1; } return k * Factorial(k - 1); }
            }
            """;
        var a = Norm(src, "Fact");
        var b = Norm(src, "Factorial");
        await Assert.That(b.ShapeHash).IsEqualTo(a.ShapeHash);
    }

    [Test]
    public async Task RenamedClones_SameNormalizedTokenStream_AndBag()
    {
        var a = Norm(RenamedPair, "Sum");
        var b = Norm(RenamedPair, "Add");
        await Assert.That(b.Tokens.Select(t => (t.Kind, t.Text)).SequenceEqual(a.Tokens.Select(t => (t.Kind, t.Text)))).IsTrue();
        await Assert.That(a.SubtreeBag.SequenceEqual(b.SubtreeBag)).IsTrue();
        await Assert.That(a.SubtreeBag).IsNotEmpty();
    }

    [Test]
    [Arguments("s.Add<IFoo, Foo>(new Box<Foo>(1));", "s.Add<IBar, Bar>(new Box<Bar>(1));", true)]
    [Arguments("s.Add<Box<Foo>, Foo>(null);", "s.Add<Bar, Box<Bar>>(null);", true)]
    [Arguments("Get<Foo>(s, 1);", "Get<Bar>(s, 1);", true)]
    [Arguments("s?.Add<IFoo, Foo>(null);", "s?.Add<IBar, Bar>(null);", true)]
    [Arguments("_ = new N.Box<Foo>(1);", "_ = new N.Box<Bar>(1);", true)]
    [Arguments("_ = Box<Foo>.Create(s, 1);", "_ = Box<Bar>.Create(s, 1);", true)]
    [Arguments("s.Add<IFoo, Foo>(null);", "s.Add<IFoo>(null);", false)]      // another overload
    [Arguments("s.Add<IFoo, Foo>(null);", "s.Remove<IFoo, Foo>(null);", false)]
    [Arguments("Box<Foo> x = null;", "Box<Bar> x = null;", false)]            // not a call
    [Arguments("_ = typeof(Box<Foo>);", "_ = typeof(Box<Bar>);", false)]
    [Arguments("_ = new Foo();", "_ = new Bar();", false)]
    public async Task TypeArgumentsOfCalls_AreNotPartOfTheSubtrees_ButStayInTheShape(string first, string second, bool same)
    {
        // Binding is not needed: the rule is syntactic.
        var a = Norm($"class A {{ void F(S s) {{ {first} }} }}", "F");
        var b = Norm($"class A {{ void F(S s) {{ {second} }} }}", "F");
        await Assert.That(a.SubtreeBag.SequenceEqual(b.SubtreeBag)).IsEqualTo(same);
        await Assert.That(a.ShapeHashP).IsNotEqualTo(b.ShapeHashP);
    }

    [Test]
    public async Task Tokens_CarryRelativeLineOffsets()
    {
        const string src = "class A { public int F(int x) {\n int y = x + 1;\n return y;\n } }";
        var n = Norm(src, "F");
        await Assert.That(n.Tokens[0].Line).IsEqualTo(0);
        await Assert.That(n.Tokens.Max(t => t.Line) >= 2).IsTrue();
    }
}
