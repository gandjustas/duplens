using System.Text.Json;
using DupLens.Core;
using DupLens.Reporting;
using DupLens.Roslyn;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace DupLens.Tests.Unit;

/// <summary>Different methods of one class that repeat a step are shown apart from clones and never fail the build.</summary>
public sealed class SharedFragmentTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "duplens-fragments-" + Guid.NewGuid().ToString("N"));

    private const string Step = """
        var total = 0;
        foreach (var line in lines)
        {
          var parts = line.Split(';');
          if (parts.Length > 1 && parts[0].Length > 0) total += parts[1].Trim().Length;
        }
        """;

    private const string Checks = "if (lines.Length == 0) throw new System.ArgumentException(\"empty\");\nDrop(lines.Length);\n";

    private static ExtractedUnit Unit(string name, string body, string owner = "Orders", string project = "P", string? file = null, int start = 0, int length = 100, bool test = false)
    {
        var (model, node) = TestCompilation.Method(
            $"class C {{ static void Save(int n) {{ }} static void Drop(int n) {{ }}\nint {name}(string[] lines)\n{{\n{body}\n}} }}", name);
        var shape = ShapeNormalizer.Normalize(node, model);
        var (content, api, refs) = ContentAnalyzer.Analyze(node, model);
        var (behavior, sig) = BehaviorAnalyzer.Analyze((MethodDeclarationSyntax)node, model);
        var info = new UnitInfo(file ?? $"/src/{name}.cs", project, "net10.0", $"M:{owner}.{name}", UnitKind.Method, owner, name, start, start + length, 1, 40,
            shape.TokenCount, shape.StatementCount, test);
        return new ExtractedUnit(info, shape.RawTokenHash, shape.ShapeHash, shape.ShapeHashP, content, shape.Tokens, shape.SubtreeBag,
            Winnowing.Compute(shape.Tokens), api, refs, Behavior: behavior, BehaviorSig: sig);
    }

    private static ExtractedUnit First(string owner = "Orders", string project = "P", bool test = false) =>
        Unit("Import", Step + "\nSave(total);\nreturn total;", owner, project, test: test);

    private static ExtractedUnit Second(string owner = "Orders", string project = "P", bool test = false) =>
        Unit("Check", Checks + Step.Replace("total", "sum", StringComparison.Ordinal) + "\nif (sum > 9) Drop(sum);\nreturn -sum;", owner, project, test: test);

    /// <summary>Two runs of one size are common. Which of them is taken decides whether the place is listed.</summary>
    [Test]
    public async Task OrderOfMethods_DoesNotMatter()
    {
        static string Run(string name, string and) => string.Concat(Enumerable.Repeat($"{name} = lines.Length > 1 {and} lines[0].Length > 2;\n", 5));
        const string start = "bool one = false, two = false;\n", end = "return one ? 1 : two ? 2 : 3;";
        ExtractedUnit a = Unit("A", start + Run("one", "&&") + "Drop(1);\n" + Run("two", "&") + end),
            b = Unit("B", start + Run("two", "&") + "Save(2);\n" + Run("one", "&&") + end, "Users");
        CommonFragment forward = CommonFragment.Find(a, b)!, backward = CommonFragment.Find(b, a)!;
        await Assert.That(forward.HasLogic).IsTrue();
        await Assert.That(backward).IsEqualTo(forward with { Lines = new FragmentPair(forward.Lines.StartLineB, forward.Lines.EndLineB, forward.Lines.StartLineA, forward.Lines.EndLineA, forward.Lines.TokensMatched) });
        await Assert.That(SharedFragments.Find([a, b], []).Listed).HasSingleItem();
        await Assert.That(SharedFragments.Find([b, a], []).Listed).HasSingleItem();
    }

    /// <summary>A step of different classes needs a decision in it. Checks for null are none, any other condition is.</summary>
    [Test]
    [Arguments("if (x == null) throw new System.ArgumentNullException(nameof(x));", false)]
    [Arguments("if (x is null) { throw new System.ArgumentNullException(nameof(x)); }", false)]
    [Arguments("if (string.IsNullOrEmpty(x) || y == null) throw new System.ArgumentException(\"empty\", nameof(x));", false)]
    [Arguments("if (string.IsNullOrWhiteSpace(x)) { throw new System.ArgumentException(\"empty\", nameof(x)); }", false)]
    [Arguments("if (x == null) x = y;", true)]
    [Arguments("if (x == null) throw new System.ArgumentNullException(nameof(x)); else Save(x.Length);", true)]
    [Arguments("if (x.Length == 0) throw new System.ArgumentException(\"empty\", nameof(x));", true)]
    [Arguments("if (x == null || x.Length > 9) throw new System.ArgumentException(\"long\", nameof(x));", true)]
    [Arguments("if (x == null || x.StartsWith(y)) throw new System.ArgumentException(\"start\", nameof(x));", true)]
    [Arguments("if (x != null) throw new System.ArgumentException(\"extra\", nameof(x));", true)]
    public async Task NullChecksAlone_AreNotAStepOfDifferentClasses(string check, bool listed)
    {
        string body = "string x = lines[0], y = lines[1];\n" + string.Join('\n', Enumerable.Repeat(check, 8)) + "\n";
        ExtractedUnit a = Unit("A", body + "Save(1);\nreturn 1;"), b = Unit("B", "Drop(2);\n" + body + "return 2;", "Users");
        var found = SharedFragments.Find([a, b], []);
        await Assert.That(found.Listed).Count().IsEqualTo(listed ? 1 : 0);
        await Assert.That(found.Others).IsEqualTo(listed ? 0 : 1);
        await Assert.That(SharedFragments.Find([a, Unit("B", "Drop(2);\n" + body + "return 2;")], []).Listed).HasSingleItem(); // in one class it is cheap to share
    }

    /// <summary>Two methods share two steps that are equal in everything but the text, in opposite places. One of them is taken,
    /// and it must be the same one in every order: the third method has only the first step.</summary>
    [Test]
    public async Task OrderOfMethods_DoesNotMatter_WhenStepsAreEqual()
    {
        static string Run(string call) => string.Concat(Enumerable.Repeat($"{call}(lines.Length + lines.Length + lines.Length);\n", 6));
        ExtractedUnit foo = Unit("Foo", "Drop(1);\n" + Run("Save") + "Drop(2);\n" + Run("Drop") + "return 1;"),
            bar = Unit("Bar", "Save(3);\n" + Run("Drop") + "Save(4);\n" + Run("Save") + "return 2;"),
            baz = Unit("Baz", "Drop(5);\n" + Run("Save") + "return 3;");
        static string Found(params ExtractedUnit[] units) => string.Join('\n', SharedFragments.Find(units, []).Listed
            .Select(f => string.Join(' ', f.Places.Select(p => $"{p.Unit.Info.Name}:{p.StartLine}-{p.EndLine}"))));
        string expected = Found(foo, bar, baz);
        await Assert.That(expected).IsNotEmpty();
        foreach (var order in new ExtractedUnit[][] { [foo, baz, bar], [bar, foo, baz], [bar, baz, foo], [baz, foo, bar], [baz, bar, foo] })
            await Assert.That(Found(order)).IsEqualTo(expected);
        var forward = CommonFragment.Find(foo, bar)!.Lines;
        await Assert.That(CommonFragment.Find(bar, foo)!.Lines)
            .IsEqualTo(new FragmentPair(forward.StartLineB, forward.EndLineB, forward.StartLineA, forward.EndLineA, forward.TokensMatched));
    }

    /// <summary>A large group is not compared pair by pair, and pairs of different classes are not listed. Methods of one class
    /// have to be linked wherever they are in the solution.</summary>
    [Test]
    [Arguments(60)]
    [Arguments(61)]
    [Arguments(150)]
    public async Task ManyMethodsOfTwoClasses_AreFoundInAnyOrder(int count)
    {
        ExtractedUnit[] kinds = [First(), First("Users")];
        var units = Enumerable.Range(0, count).Select(i => kinds[i % 2] is var u
            ? u with { Info = u.Info with { FilePath = $"/src/M{i:D3}.cs", SymbolKey = $"M:{u.Info.OwnerType}.M{i:D3}", Name = $"M{i:D3}" } } : u).ToArray();
        foreach (var order in new[] { units, [.. units.OrderBy(u => u.Info.OwnerType)], [.. units.Reverse()] })
        {
            var found = SharedFragments.Find(order, []);
            await Assert.That(found.Listed.Select(f => f.Places.Count).Order().SequenceEqual([count / 2, count - count / 2])).IsTrue();
            await Assert.That(found.Others).IsEqualTo(1);
        }
    }

    [Test]
    public async Task RepeatedStepOfDifferentMethods_IsListedWithItsLines()
    {
        var found = SharedFragments.Find([First(), Second()], []);
        var fragment = found.Listed.Single();
        await Assert.That(found.Others).IsEqualTo(0);
        await Assert.That(fragment.Largest.Outputs).IsEqualTo(1);
        // Two lines of checks precede the step in the second method, whose places come first by file.
        await Assert.That(fragment.Places.Select(p => p.Unit.Info.Name).SequenceEqual(["Check", "Import"])).IsTrue();
        await Assert.That(fragment.Places[0].StartLine - fragment.Places[1].StartLine).IsEqualTo(2);
        await Assert.That(fragment.Places[0].EndLine - fragment.Places[0].StartLine).IsEqualTo(5);
    }

    [Test]
    [Arguments("Users", "P")] // another class
    [Arguments("Orders", "Q")] // a class with the same name in another project
    public async Task OtherClass_IsOnlyCounted(string owner, string project)
    {
        var found = SharedFragments.Find([First(), Second(owner, project)], []);
        await Assert.That(found.Listed).IsEmpty();
        await Assert.That(found.Others).IsEqualTo(1);
    }

    [Test]
    public async Task StepWithSeveralResults_IsOnlyCounted()
    {
        string step = "var count = 0;\n" + Step.Replace("total += ", "count += total += ", StringComparison.Ordinal);
        var found = SharedFragments.Find([Unit("A", step + "\nSave(total);\nreturn count;"), Unit("B", Checks + step + "\nDrop(count);\nreturn total;")], []);
        await Assert.That(found.Listed).IsEmpty();
        await Assert.That(found.Others).IsEqualTo(1);
    }

    /// <summary>At least 75 tokens with a loop and a condition: worth a shared home outside the class.</summary>
    private const string LargeStep = Step + """

        foreach (var line in lines)
        {
          if (line.StartsWith('#') && line.Length > 1) total -= line.Substring(1).Length;
        }
        """;

    [Test]
    [Arguments("Users", "P")]
    [Arguments("Orders", "Q")]
    public async Task LargeStepWithLogic_IsListedForOtherClasses(string owner, string project)
    {
        var found = SharedFragments.Find([Unit("Import", LargeStep + "\nSave(total);\nreturn total;"),
            Unit("Check", Checks + LargeStep + "\nif (total > 9) Drop(total);\nreturn -total;", owner, project)], []);
        await Assert.That(found.Others).IsEqualTo(0);
        string line = ReportMessages.SharedFragment(found.Listed.Single());
        await Assert.That(line).Contains($"{owner}.Check ");
        await Assert.That(line).Contains("Orders.Import ");
        await Assert.That(line.Contains("Projects: Q, P.", StringComparison.Ordinal)).IsEqualTo(project == "Q");
    }

    [Test]
    public async Task LargeStepWithTwoResults_IsListedAndWithThreeIsCounted()
    {
        static SharedFragments Find(string more, string use) => SharedFragments.Find(
            [Unit("A", more + LargeStep.Replace("total += ", "count += total += ", StringComparison.Ordinal) + "\nSave(total);\nreturn count" + use + ";"),
             Unit("B", Checks + more + LargeStep.Replace("total += ", "count += total += ", StringComparison.Ordinal) + "\nDrop(count" + use + ");\nreturn total;")], []);
        var two = Find("var count = 0;\n", "");
        await Assert.That(two.Listed.Single().Largest.Outputs).IsEqualTo(2);
        await Assert.That(ReportMessages.FragmentSize(two.Listed[0])).Contains("values to return: 2");
        var three = Find("var count = 0;\nvar size = lines.Length;\n", " + size");
        await Assert.That(three.Listed).IsEmpty();
        await Assert.That(three.Others).IsEqualTo(1);
    }

    /// <summary>A list of calls or assignments repeats the shape of the data, not a decision.</summary>
    [Test]
    public async Task LargeListOfCalls_IsOnlyCountedForOtherClasses()
    {
        string calls = string.Concat(Enumerable.Range(0, 8).Select(i => $"Save(lines[{i}].Trim().Length);\n"));
        ExtractedUnit[] In(string other) => [Unit("A", calls + "return 1;"), Unit("B", Checks + calls + "Drop(2);\nreturn -1;", other)];
        var found = SharedFragments.Find(In("Users"), []);
        await Assert.That(found.Listed).IsEmpty();
        await Assert.That(found.Others).IsEqualTo(1);
        await Assert.That(SharedFragments.Find(In("Orders"), []).Listed.Single().Largest.Lines.TokensMatched).IsGreaterThanOrEqualTo(75);
    }

    [Test]
    public async Task PairOfOneFamily_IsNotRepeated()
    {
        var family = new CloneFamily(CloneKind.BehaviorDivergent, [First(), Second()], 1, "", false);
        var found = SharedFragments.Find([First(), Second()], [family]);
        await Assert.That(found.Listed.Count + found.Others).IsEqualTo(0);
    }

    [Test]
    public async Task ShortStep_IsNotFound()
    {
        const string step = "var n = lines.Length;\nSave(n);\nDrop(n);\n";
        var found = SharedFragments.Find([Unit("A", step + Step + "return total;"), Unit("B", Checks + step + "return n * n;")], []);
        await Assert.That(found.Listed.Count + found.Others).IsEqualTo(0);
    }

    [Test]
    public async Task TestsAndMigrations_AreIgnored()
    {
        static int Count(params ExtractedUnit[] units) => SharedFragments.Find(units, []) is var f ? f.Listed.Count + f.Others : 0;
        await Assert.That(Count(First(test: true), Second(test: true))).IsEqualTo(0);
        await Assert.That(Count(First(), Second(test: true))).IsEqualTo(0);
        await Assert.That(Count(First("Shop.Migrations"), Second("Shop.Migrations"))).IsEqualTo(0);
        await Assert.That(Count(First("Shop.AddIndexMigration"), Second("Shop.AddIndexMigration"))).IsEqualTo(0);
        await Assert.That(Count(First() with { Info = First().Info with { FilePath = "/src/Migrations/Step1.cs" } }, Second())).IsEqualTo(0);
        await Assert.That(Count(First("Shop.MigrationService"), Second("Shop.MigrationService"))).IsEqualTo(1);
    }

    /// <summary>A local function is reported as a method of its own, and its text is a part of the method around it.</summary>
    [Test]
    public async Task LocalFunction_DoesNotRepeatItsMethod()
    {
        ExtractedUnit At(ExtractedUnit u, int start, int length) => u with { Info = u.Info with { FilePath = "/src/Orders.cs", StartOffset = start, EndOffset = start + length } };
        await Assert.That(SharedFragments.Find([At(First(), 0, 900), At(Second(), 100, 200)], []).Listed).IsEmpty();
        await Assert.That(SharedFragments.Find([At(First(), 0, 100), At(Second(), 100, 200)], []).Listed).HasSingleItem();
    }

    /// <summary>Both methods contain a copy of one local function. The copy is a finding of its own, or a clone shown elsewhere.</summary>
    [Test]
    public async Task CopiedLocalFunctions_AreNotRepeatedByTheirMethods()
    {
        const string outerA = "int Inner()\n{\n" + Step + "\nreturn total;\n}\nSave(Inner());\nreturn 1;";
        const string outerB = Checks + "int Inner()\n{\n" + Step + "\nreturn total;\n}\nDrop(Inner());\nDrop(2);\nreturn -1;";
        ExtractedUnit At(string name, string body, string file, int start, int length, int line, int lines) => Unit(name, body, file: file, start: start, length: length) is var u
            ? u with { Info = u.Info with { StartLine = line, EndLine = line + lines } } : u;
        // The local functions start at lines 3 and 5 of their files.
        ExtractedUnit a = At("A", outerA, "/src/A.cs", 0, 900, 1, 20), b = At("B", outerB, "/src/B.cs", 0, 900, 1, 20);
        ExtractedUnit localA = At("LocalA", Step + "\nreturn total;", "/src/A.cs", 100, 300, 3, 9), localB = At("LocalB", Step + "\nreturn total;", "/src/B.cs", 100, 300, 5, 9);

        var family = new CloneFamily(CloneKind.ExactT1, [localA, localB], 1, "", false);
        await Assert.That(SharedFragments.Find([a, b], []).Listed).HasSingleItem();
        await Assert.That(SharedFragments.Find([a, b, localA, localB], [family]).Listed).IsEmpty();
    }

    [Test]
    public async Task OneFileInTwoProjects_IsOneText()
    {
        var found = SharedFragments.Find([First(), Second(), First(project: "Q"), Second(project: "Q")], []);
        await Assert.That(found.Listed.Single().Places.Count).IsEqualTo(2);
        await Assert.That(found.Others).IsEqualTo(0);
    }

    [Test]
    public async Task SameStepInManyMethods_IsOneFinding()
    {
        // More methods than are compared with each other.
        var units = Enumerable.Range(0, 70).Select(i => Unit($"M{i:D2}", Step + string.Concat(Enumerable.Repeat("\nSave(total);", i % 5 + 1)) + $"\nDrop({i});\nreturn total;")).ToList();
        var found = SharedFragments.Find(units, []);
        await Assert.That(found.Listed.Single().Places.Count).IsEqualTo(70);
    }

    [Test]
    public async Task Reports_ShowFragmentsApartFromClones()
    {
        var fragments = SharedFragments.Find([First(), Second()], []) with { Others = 3 };
        var result = new ScanResult([], 2, 2, 1, TimeSpan.FromSeconds(1), false, "msbuild", [], [], Fragments: fragments);
        foreach (var writer in new IReportWriter[] { new TextReportWriter(), new HtmlReportWriter(), new SarifReportWriter(), new JsonReportWriter() })
            await writer.WriteAsync(result, _dir, CancellationToken.None);
        async Task<string> ReadAsync(string extension) => await File.ReadAllTextAsync(Path.Combine(_dir, "duplens-report." + extension));

        string text = await ReadAsync("txt");
        await Assert.That(text).Contains("Shared fragments: places 1, methods 2");
        await Assert.That(text).Contains("Places not shown: 3");
        await Assert.That(text).Contains("Orders: Check src/Check.cs:");
        await Assert.That(text).Contains("return one value");
        await Assert.That(text).DoesNotContain("nothing to unite");
        await Assert.That(await ReadAsync("html")).Contains("\"owners\":[\"Orders\"]");
        await Assert.That(await ReadAsync("sarif")).Contains("Shared fragments: places 1");
        using var json = JsonDocument.Parse(await ReadAsync("json"));
        var root = json.RootElement.GetProperty("result");
        var listed = root.GetProperty("sharedFragments").GetProperty("listed")[0];
        await Assert.That(root.GetProperty("sharedFragments").GetProperty("others").GetInt32()).IsEqualTo(3);
        await Assert.That(root.GetProperty("units")[listed.GetProperty("places")[0].GetProperty("member").GetInt32()].GetProperty("info").GetProperty("name").GetString()).IsEqualTo("Check");
        await Assert.That(root.GetProperty("families").GetArrayLength()).IsEqualTo(0);
        await Assert.That(result.Fails(new CloneFamily(CloneKind.BehaviorDivergent, [First()], 1, "", false))).IsFalse();
    }

    [Test]
    public async Task Text_ListsAllFragmentsOnlyOnRequest()
    {
        var one = SharedFragments.Find([First(), Second()], []).Listed[0];
        var many = new SharedFragments([.. Enumerable.Repeat(one, ReportMessages.MaxFragments + 5)], 0);
        async Task<int> CountAsync(InformationalDetail detail)
        {
            await new TextReportWriter().WriteAsync(new ScanResult([], 2, 2, 1, TimeSpan.Zero, false, "msbuild", [], [], Informational: detail, Fragments: many), _dir, CancellationToken.None);
            return (await File.ReadAllLinesAsync(Path.Combine(_dir, "duplens-report.txt"))).Count(l => l.StartsWith("  • Orders:", StringComparison.Ordinal));
        }
        await Assert.That(await CountAsync(InformationalDetail.Summary)).IsEqualTo(ReportMessages.MaxFragments);
        await Assert.That(await CountAsync(InformationalDetail.Full)).IsEqualTo(ReportMessages.MaxFragments + 5);
    }

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch { /* best effort */ }
    }
}
