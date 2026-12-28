using System.Text.Json;
using DupLens.Core;
using DupLens.Reporting;
using DupLens.Roslyn;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace DupLens.Tests.Unit;

/// <summary>A copy that got a check or a variable of its own is shown apart from clones and never fails the build.</summary>
public sealed class ExtendedCopiesTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "duplens-extended-" + Guid.NewGuid().ToString("N"));

    private const string Body = """
        var total = 0;
        var name = lines[0].Trim();
        foreach (var line in lines)
        {
          var parts = line.Split(';');
          if (parts.Length < 2 || parts[0].Length == 0) continue;
          if (parts[0].StartsWith('#')) total -= parts[1].Trim().Length;
          else total += parts[1].Trim().Length;
        }
        while (total > 1000) total = total / 2;
        Save(total + name.Length);
        return total;
        """;

    /// <summary>The first variable shifts the numbers of all the others.</summary>
    private const string Extra = """
        var limit = lines.Length;
        if (limit == 0) throw new System.ArgumentException("empty");
        Drop(limit);

        """;

    private static ExtractedUnit Unit(string name, string body, string owner = "Orders", bool test = false, string? file = null)
    {
        var (model, node) = TestCompilation.Method(
            $"class C {{ static void Save(int n) {{ }} static void Drop(int n) {{ }}\nint {name}(string[] lines)\n{{\n{body}\n}} }}", name);
        var shape = ShapeNormalizer.Normalize(node, model);
        var (content, api, refs) = ContentAnalyzer.Analyze(node, model);
        var (behavior, sig) = BehaviorAnalyzer.Analyze((MethodDeclarationSyntax)node, model);
        var info = new UnitInfo(file ?? $"/src/{name}.cs", "P", "net10.0", $"M:{owner}.{name}", UnitKind.Method, owner, name, 0, 100, 1, 40,
            shape.TokenCount, shape.StatementCount, test);
        return new ExtractedUnit(info, shape.RawTokenHash, shape.ShapeHash, shape.ShapeHashP, content, shape.Tokens, shape.SubtreeBag,
            Winnowing.Compute(shape.Tokens), api, refs, Behavior: behavior, BehaviorSig: sig);
    }

    private static readonly ExtractedUnit Short = Unit("Import", Body), Long = Unit("Check", Extra + Body, "Users");

    [Test]
    public async Task CopyWithExtraCheck_IsFound()
    {
        var copy = ExtendedCopies.Find([Long, Short], []).Single();
        await Assert.That(copy.Members.Select(m => m.Info.Name).SequenceEqual(["Check", "Import"])).IsTrue();
        await Assert.That(copy.Pairs.Single().Shorter).IsEqualTo(Short);
        await Assert.That(copy.Pairs[0].Longer).IsEqualTo(Long);
        // The numbers of variables differ everywhere, yet the whole shorter method is found.
        await Assert.That(copy.Pairs[0].Common).IsEqualTo(Short.Tokens.Length);
    }

    [Test]
    public async Task ReportedPair_IsNotRepeated()
    {
        CloneFamily Family(CloneKind kind, ReviewLevel review) => new(kind, [Short, Long], 1, "", false) { Review = review };
        await Assert.That(ExtendedCopies.Find([Short, Long], [Family(CloneKind.GappedT3, ReviewLevel.Inspect)])).IsEmpty();
        await Assert.That(ExtendedCopies.Find([Short, Long], [Family(CloneKind.BehaviorDivergent, ReviewLevel.Inspect)])).IsEmpty();
        // Informational findings are folded into counts, nobody sees the pair there.
        await Assert.That(ExtendedCopies.Find([Short, Long], [Family(CloneKind.BehaviorDivergent, ReviewLevel.Informational)])).HasSingleItem();
    }

    [Test]
    public async Task TestsAndMigrations_AreIgnored()
    {
        await Assert.That(ExtendedCopies.Find([Short, Unit("Check", Extra + Body, test: true)], [])).IsEmpty();
        await Assert.That(ExtendedCopies.Find([Short, Unit("Check", Extra + Body, file: "/src/Migrations/Step1.cs")], [])).IsEmpty();
    }

    [Test]
    public async Task ManyLookAlikes_AreAPattern()
    {
        ExtractedUnit Variant(int i) => Unit($"M{i}", string.Concat(Enumerable.Repeat($"Drop({i});\n", i)) + Body);
        await Assert.That(ExtendedCopies.Find([Variant(0), Variant(1), Variant(2)], []).Single().Members.Count).IsEqualTo(3);
        await Assert.That(ExtendedCopies.Find([Variant(0), Variant(1), Variant(2), Variant(3)], [])).IsEmpty();
    }

    /// <summary>Lists repeat the shape of the data, not a decision.</summary>
    [Test]
    public async Task ListOfCalls_IsNotFound()
    {
        string calls = string.Concat(Enumerable.Range(0, 14).Select(i => $"Save(lines[{i}].Trim().Length);\n"));
        await Assert.That(ExtendedCopies.Find([Unit("A", calls + "return 1;"), Unit("B", Extra + calls + "return 1;")], [])).IsEmpty();
    }

    /// <summary>Few branches or little code repeat by coincidence.</summary>
    [Test]
    public async Task SimpleOrShortMethod_IsNotFound()
    {
        string simple = Body.Replace("while (total > 1000) total = total / 2;", "", StringComparison.Ordinal).Replace(" || parts[0].Length == 0", "", StringComparison.Ordinal);
        string filler = string.Concat(Enumerable.Range(0, 3).Select(i => $"Save(name.Length + {i});\n"));
        await Assert.That(ExtendedCopies.Find([Unit("A", simple + filler), Unit("B", Extra + simple + filler)], [])).IsEmpty();
        const string little = "foreach (var line in lines)\n{\nif (line.Length > 1 && line[0] == '#') Save(line.Trim().Length);\nwhile (line.Length < 1) Drop(1);\nif (line.Length > 5) return 1;\n}\nreturn 0;";
        await Assert.That(ExtendedCopies.Find([Unit("A", little), Unit("B", "Drop(5);\n" + little)], [])).IsEmpty();
    }

    [Test]
    public async Task OtherCalls_AreNotFound()
    {
        var other = Long with { ApiSet = [.. Long.ApiSet.Select(a => a + "Other")] };
        await Assert.That(ExtendedCopies.Find([Short, other], [])).IsEmpty();
    }

    [Test]
    public async Task MuchLongerMethod_IsNotFound()
    {
        string more = string.Concat(Enumerable.Range(0, 20).Select(i => $"Drop(lines[{i}].Length);\n"));
        await Assert.That(ExtendedCopies.Find([Short, Unit("B", more + Body)], [])).IsEmpty();
    }

    /// <summary>Of two equally long common parts one has the fourth branch, the other has "&amp;" in its place.</summary>
    private static string Ambiguous(string condition) => $$"""
        var name = lines[0].Trim();
        var upper = name.ToUpperInvariant().Replace('a', 'b');
        Save(upper.IndexOf('x') + name.Length);
        var rest = lines[1].Substring(2).TrimEnd('-').Split(',');
        Drop(rest.Length * 2 - upper.LastIndexOf('y'));
        Save(string.Join("+", rest).Length);
        foreach (var line in lines)
        {
          if (line.Length == 0) Drop(1);
          bool same = line == name, second = line.Length > 1, third = line.Length > 2;
          if ({{condition}}) Drop(2);
        }
        return name.Length;
        """;

    [Test]
    public async Task OrderOfMethods_DoesNotMatter()
    {
        ExtractedUnit a = Unit("A", Ambiguous("same & second && third")),
            b = Unit("B", Ambiguous("same && second & third"));
        await Assert.That(ExtendedCopies.Find([a, b], [])).HasSingleItem();
        await Assert.That(ExtendedCopies.Find([b, a], [])).HasSingleItem();
    }

    /// <summary>One length, but one method repeats itself and has fewer fingerprints to share.</summary>
    [Test]
    public async Task Candidates_DoNotDependOnTheOrder()
    {
        static ExtractedUnit Of(string name, IEnumerable<int> tokens) => Unit(name, Body) is var u
            ? u with { Tokens = [.. tokens.Select(t => new NormToken(1, "t" + t, 0))] } : null!;
        var random = new Random(5);
        int different = 0;
        for (int n = 0; n < 200; n++)
        {
            int[] common = [.. Enumerable.Range(0, 90).Select(_ => random.Next(12))];
            ExtractedUnit a = Of("A", common.Concat(Enumerable.Repeat(1, 40))), b = Of("B", common.Concat(Enumerable.Range(0, 40).Select(_ => random.Next(12))));
            int forward = ExtendedCopies.Candidates([a, b], [], new ParallelOptions()).Sum(c => c.Count);
            await Assert.That(ExtendedCopies.Candidates([b, a], [], new ParallelOptions()).Sum(c => c.Count)).IsEqualTo(forward);
            different += forward;
        }
        await Assert.That(different).IsBetween(1, 200);
    }

    /// <summary>The best of all longest common subsequences, whichever method comes first.</summary>
    [Test]
    public async Task CommonBranches_MatchesTheFullSearch()
    {
        static (int Length, int Branches) Best(int[] a, int[] b, int i, int j)
        {
            if (i == a.Length || j == b.Length) return default;
            (int Length, int Branches) best = Best(a, b, i + 1, j), other = Best(a, b, i, j + 1);
            if (other.CompareTo(best) > 0) best = other;
            if (a[i] != b[j]) return best;
            var rest = Best(a, b, i + 1, j + 1);
            rest = (rest.Length + 1, rest.Branches + (a[i] < 2 ? 1 : 0));
            return rest.CompareTo(best) > 0 ? rest : best;
        }
        static int Branches(int[] a, int[] b) => ExtendedCopies.CommonBranches(a, b, [.. a.Select(t => t < 2)]);
        var random = new Random(11);
        for (int n = 0; n < 300; n++)
        {
            int[] a = [.. Enumerable.Range(0, random.Next(1, 9)).Select(_ => random.Next(4))];
            int[] b = [.. Enumerable.Range(0, random.Next(1, 9)).Select(_ => random.Next(4))];
            await Assert.That(Branches(a, b)).IsEqualTo(Best(a, b, 0, 0).Branches);
            await Assert.That(Branches(b, a)).IsEqualTo(Branches(a, b));
        }
    }

    /// <summary>Generated methods may form a family of thousands. Its own pairs are known, one with another method is not.</summary>
    [Test]
    public async Task LargeReportedFamily_IsNotComparedWithItself()
    {
        ExtractedUnit[] same = [.. Enumerable.Range(0, 400).Select(i => Short with { Info = Short.Info with { FilePath = $"/src/G{i}.cs" } })];
        var family = new CloneFamily(CloneKind.ExactT1, same, 1, "", false) { Review = ReviewLevel.Extract };
        var candidates = ExtendedCopies.Candidates([.. same, Long], [family], new ParallelOptions());
        await Assert.That(candidates.Sum(c => c.Count)).IsEqualTo(same.Length);
        await Assert.That(candidates.Take(same.Length).All(c => c.Single() == same.Length)).IsTrue();
    }

    /// <summary>The bit-parallel comparison agrees with the plain table, also over the border of 64 tokens.</summary>
    [Test]
    public async Task CommonLength_MatchesTheTable()
    {
        static int Table(int[] a, int[] b)
        {
            var length = new int[a.Length + 1, b.Length + 1];
            for (int i = 1; i <= a.Length; i++)
                for (int j = 1; j <= b.Length; j++)
                    length[i, j] = a[i - 1] == b[j - 1] ? length[i - 1, j - 1] + 1 : Math.Max(length[i - 1, j], length[i, j - 1]);
            return length[a.Length, b.Length];
        }
        var random = new Random(7);
        for (int n = 0; n < 300; n++)
        {
            int[] a = [.. Enumerable.Range(0, random.Next(1, 200)).Select(_ => random.Next(1 + n % 12))];
            int[] b = [.. Enumerable.Range(0, random.Next(1, 200)).Select(_ => random.Next(1 + n % 12))];
            await Assert.That(ExtendedCopies.CommonLength(a, b)).IsEqualTo(Table(a, b));
        }
    }

    [Test]
    public async Task SharedFragments_DoNotRepeatThePair()
    {
        await Assert.That(SharedFragments.Find([Short, Long], []).Listed).HasSingleItem();
        var copies = ExtendedCopies.Find([Short, Long], []);
        var fragments = SharedFragments.Find([Short, Long], [], copies);
        await Assert.That(fragments.Listed.Count + fragments.Others).IsEqualTo(0);
    }

    [Test]
    public async Task Reports_ShowCopiesApartFromClones()
    {
        var copies = ExtendedCopies.Find([Short, Long], []);
        var result = new ScanResult([], 2, 2, 1, TimeSpan.FromSeconds(1), false, "msbuild", [], [], ExtendedCopies: copies);
        foreach (var writer in new IReportWriter[] { new TextReportWriter(), new HtmlReportWriter(), new SarifReportWriter(), new JsonReportWriter() })
            await writer.WriteAsync(result, _dir, CancellationToken.None);
        async Task<string> ReadAsync(string extension) => await File.ReadAllTextAsync(Path.Combine(_dir, "duplens-report." + extension));

        string text = await ReadAsync("txt");
        await Assert.That(text).Contains("Copies with extra code: groups 1, methods 2");
        await Assert.That(text).Contains($"Users.Check src/Check.cs:1 ({Long.Tokens.Length} tokens) ↔ Orders.Import src/Import.cs:1");
        await Assert.That(text).Contains($"Common code: {Short.Tokens.Length} tokens.");
        await Assert.That(text).DoesNotContain("nothing to unite");
        await Assert.That(await ReadAsync("html")).Contains("\"owners\":[\"Users\",\"Orders\"]");
        await Assert.That(await ReadAsync("sarif")).Contains("Copies with extra code: groups 1");
        using var json = JsonDocument.Parse(await ReadAsync("json"));
        var root = json.RootElement.GetProperty("result");
        var pair = root.GetProperty("extendedCopies")[0].GetProperty("pairs")[0];
        string Name(string end) => root.GetProperty("units")[pair.GetProperty(end).GetInt32()].GetProperty("info").GetProperty("name").GetString()!;
        await Assert.That(Name("shorter")).IsEqualTo("Import");
        await Assert.That(Name("longer")).IsEqualTo("Check");
        await Assert.That(pair.GetProperty("commonTokens").GetInt32()).IsEqualTo(Short.Tokens.Length);
        await Assert.That(root.GetProperty("families").GetArrayLength()).IsEqualTo(0);
    }

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch { /* best effort */ }
    }
}
