using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace DupLens.Tests.Integration;

/// <summary>
/// Deterministic synthetic T3 corpus: 10 diverse base methods, each with two gapped mutants
/// (rename+insert, rename+try-wrap), plus a DTO/mapper trio expected to land in shape-only.
/// Ground truth: base + its two mutants form a clone group; different groups are unrelated.
/// </summary>
internal static class SyntheticCorpus
{
    public static readonly string[] Bases =
    [
        """
        namespace T3Corp;
        public sealed class Base0
        {
            public decimal Run(System.Collections.Generic.IEnumerable<decimal> amounts)
            {
                decimal total = 0m;
                int count = 0;
                foreach (var amount in amounts)
                {
                    if (amount <= 0m) { continue; }
                    total = total + amount;
                    count = count + 1;
                }
                if (count == 0) { return 0m; }
                return System.Math.Round(total / count, 2);
            }
        }
        """,
        """
        namespace T3Corp;
        public sealed class Base1
        {
            public string Run(string[] parts)
            {
                var sb = new System.Text.StringBuilder();
                int index = 0;
                foreach (var part in parts)
                {
                    sb.Append(index);
                    sb.Append(':');
                    sb.AppendLine(part);
                    index = index + 1;
                }
                return sb.ToString();
            }
        }
        """,
        """
        namespace T3Corp;
        public sealed class Base2
        {
            public System.Collections.Generic.List<int> Run(string[] tokens)
            {
                var result = new System.Collections.Generic.List<int>();
                int parsed = 0;
                foreach (var token in tokens)
                {
                    if (int.TryParse(token, out int value))
                    {
                        result.Add(value);
                        parsed = parsed + 1;
                    }
                }
                return result;
            }
        }
        """,
        """
        namespace T3Corp;
        public sealed class Base3
        {
            public int Run(string text)
            {
                var counts = new System.Collections.Generic.Dictionary<string, int>();
                string[] words = text.Split(' ');
                foreach (var word in words)
                {
                    if (word.Length == 0) { continue; }
                    counts.TryGetValue(word, out int current);
                    counts[word] = current + 1;
                }
                return counts.Count;
            }
        }
        """,
        """
        namespace T3Corp;
        public sealed class Base4
        {
            public int Run(int[] sorted, int target)
            {
                int lo = 0;
                int hi = sorted.Length - 1;
                while (lo <= hi)
                {
                    int mid = lo + (hi - lo) / 2;
                    if (sorted[mid] == target) { return mid; }
                    if (sorted[mid] < target) { lo = mid + 1; }
                    else { hi = mid - 1; }
                }
                return -1;
            }
        }
        """,
        """
        namespace T3Corp;
        public sealed class Base5
        {
            public int Run(System.Func<int> operation, int attempts)
            {
                int last = 0;
                for (int i = 0; i < attempts; i++)
                {
                    try
                    {
                        return operation();
                    }
                    catch (System.Exception)
                    {
                        last = last + 1;
                    }
                }
                return -last;
            }
        }
        """,
        """
        namespace T3Corp;
        public sealed class Base6
        {
            public int Run(System.Collections.Generic.Dictionary<int, int[]> graph, int start)
            {
                var seen = new System.Collections.Generic.HashSet<int>();
                var queue = new System.Collections.Generic.Queue<int>();
                queue.Enqueue(start);
                seen.Add(start);
                int visited = 0;
                while (queue.Count > 0)
                {
                    int node = queue.Dequeue();
                    visited = visited + 1;
                    foreach (var next in graph[node])
                    {
                        if (seen.Add(next)) { queue.Enqueue(next); }
                    }
                }
                return visited;
            }
        }
        """,
        """
        namespace T3Corp;
        public sealed class Base7
        {
            public string Run(decimal[] values)
            {
                var cells = new string[values.Length];
                for (int i = 0; i < values.Length; i++)
                {
                    cells[i] = values[i].ToString("F2");
                }
                string joined = string.Join("|", cells);
                return joined.ToUpperInvariant();
            }
        }
        """,
        """
        namespace T3Corp;
        public sealed class Base8
        {
            public System.Collections.Generic.List<System.DateTime> Run(System.DateTime start, int days)
            {
                var dates = new System.Collections.Generic.List<System.DateTime>();
                for (int offset = 0; offset < days; offset++)
                {
                    System.DateTime day = start.AddDays(offset);
                    if (day.DayOfWeek == System.DayOfWeek.Sunday) { continue; }
                    dates.Add(day);
                }
                return dates;
            }
        }
        """,
        """
        namespace T3Corp;
        public sealed class Base9
        {
            public int Run(int[,] matrix)
            {
                int sum = 0;
                int rows = matrix.GetLength(0);
                int cols = matrix.GetLength(1);
                for (int r = 0; r < rows; r++)
                {
                    for (int c = 0; c < cols; c++)
                    {
                        sum = sum + matrix[r, c];
                    }
                }
                return sum;
            }
        }
        """,
    ];

    // Three identical-shape mappers between same-named types in different namespaces: equal ShapeHashP,
    // different resolved ContentSig and unrelated APIs → the shape-only category. Built from one template.
    private static readonly string Dtos = string.Join("\n",
        Enumerable.Range(0, 3).Select(i => DtoTemplate.Replace("{i}", i.ToString(System.Globalization.CultureInfo.InvariantCulture))));

    private const string DtoTemplate = """
        namespace N{i}
        {
            public sealed class Source { public string Name { get; set; } = ""; public int Value { get; set; } public int Id { get; set; } }
            public sealed class Target { public string Name { get; set; } = ""; public int Value { get; set; } public int Id { get; set; } }
            public sealed class Map
            {
                public Target Convert(Source s)
                {
                    var t = new Target();
                    t.Name = s.Name;
                    t.Value = s.Value;
                    t.Id = s.Id;
                    return t;
                }
            }
        }
        """;

    /// <summary>Writes the corpus; returns filename → ground-truth group (−1 = DTO/shape-only).</summary>
    public static IReadOnlyDictionary<string, int> Generate(string dir)
    {
        Directory.CreateDirectory(dir);
        var groups = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        for (int i = 0; i < Bases.Length; i++)
        {
            string renamed = Rename(Bases[i]);
            string mutA = InsertDead(renamed);
            string mutB = TryWrap(renamed);
            File.WriteAllText(Path.Combine(dir, $"Base{i}.cs"), Bases[i]);
            File.WriteAllText(Path.Combine(dir, $"Mut{i}A.cs"), mutA.Replace($"class Base{i}", $"class Mut{i}A"));
            File.WriteAllText(Path.Combine(dir, $"Mut{i}B.cs"), mutB.Replace($"class Base{i}", $"class Mut{i}B"));
            groups[$"Base{i}.cs"] = i;
            groups[$"Mut{i}A.cs"] = i;
            groups[$"Mut{i}B.cs"] = i;
        }
        File.WriteAllText(Path.Combine(dir, "Dtos.cs"), Dtos);
        groups["Dtos.cs"] = -1;

        File.WriteAllText(Path.Combine(dir, "T3Corp.csproj"), """
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup>
                <TargetFramework>net10.0</TargetFramework>
                <Nullable>enable</Nullable>
                <ImplicitUsings>enable</ImplicitUsings>
                <IsPackable>false</IsPackable>
                <NoWarn>$(NoWarn);CS0219;CS0168</NoWarn>
              </PropertyGroup>
            </Project>
            """);
        return groups;
    }

    private static readonly Lazy<List<MetadataReference>> Refs = new(() =>
        ((string)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES")!)
            .Split(Path.PathSeparator)
            .Where(p => p.EndsWith(".dll", StringComparison.OrdinalIgnoreCase))
            .Select(p => (MetadataReference)MetadataReference.CreateFromFile(p))
            .ToList());

    private static CSharpCompilation Compile(string source) =>
        CSharpCompilation.Create("Mut", [CSharpSyntaxTree.ParseText(source)], Refs.Value,
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));

    /// <summary>Throws if any generated source has compile errors (mutation safety net).</summary>
    public static void AssertCompiles(IEnumerable<string> sources)
    {
        foreach (var src in sources)
        {
            var errors = Compile(src).GetDiagnostics()
                .Where(d => d.Severity == DiagnosticSeverity.Error).ToList();
            if (errors.Count > 0)
                throw new InvalidOperationException("Generated corpus does not compile: " +
                    string.Join("; ", errors.Select(e => e.GetMessage(System.Globalization.CultureInfo.InvariantCulture))) + "\n" + src);
        }
    }

    private static string Rename(string source)
    {
        var comp = Compile(source);
        var tree = comp.SyntaxTrees[0];
        var model = comp.GetSemanticModel(tree);
        var root = tree.GetRoot();
        var map = new Dictionary<ISymbol, string>(SymbolEqualityComparer.Default);
        foreach (var node in root.DescendantNodes())
        {
            ISymbol? sym = node switch
            {
                MethodDeclarationSyntax m => model.GetDeclaredSymbol(m),
                ParameterSyntax p => model.GetDeclaredSymbol(p),
                VariableDeclaratorSyntax v => model.GetDeclaredSymbol(v),
                SingleVariableDesignationSyntax d => model.GetDeclaredSymbol(d),
                ForEachStatementSyntax f => model.GetDeclaredSymbol(f),
                _ => null,
            };
            if (sym is not null && !map.ContainsKey(sym)) map[sym] = sym.Name + "R";
        }
        return new Renamer(model, map).Visit(root).ToFullString();
    }

    private static string InsertDead(string source)
    {
        var root = CSharpSyntaxTree.ParseText(source).GetRoot();
        var method = root.DescendantNodes().OfType<MethodDeclarationSyntax>().First();
        var body = method.Body!;
        // Dead statements as side-effect-free calls: inserting a NEW local would shift the positional
        // alpha-renaming slots of every later local and diverge the normalized stream (a documented
        // limitation of positional slots); dead calls exercise gapped insertion without that artifact.
        var dead1 = SyntaxFactory.ParseStatement("System.GC.KeepAlive(null);").WithTrailingTrivia(SyntaxFactory.ElasticCarriageReturnLineFeed);
        var dead2 = SyntaxFactory.ParseStatement("System.GC.KeepAlive(null);").WithTrailingTrivia(SyntaxFactory.ElasticCarriageReturnLineFeed);
        var newStmts = body.Statements.Insert(1, dead1).Insert(2, dead2);
        return root.ReplaceNode(method, method.WithBody(body.WithStatements(newStmts))).ToFullString();
    }

    private static string TryWrap(string source)
    {
        var root = CSharpSyntaxTree.ParseText(source).GetRoot();
        var method = root.DescendantNodes().OfType<MethodDeclarationSyntax>().First();
        var body = method.Body!;
        var tryStmt = SyntaxFactory.TryStatement()
            .WithBlock(body)
            .WithCatches(SyntaxFactory.SingletonList(
                SyntaxFactory.CatchClause()
                    .WithDeclaration(SyntaxFactory.CatchDeclaration(SyntaxFactory.ParseTypeName("System.Exception")))
                    .WithBlock(SyntaxFactory.Block(SyntaxFactory.ThrowStatement()))));
        var newBody = SyntaxFactory.Block(tryStmt);
        return root.ReplaceNode(method, method.WithBody(newBody)).ToFullString();
    }

    private sealed class Renamer(SemanticModel model, Dictionary<ISymbol, string> map) : CSharpSyntaxRewriter
    {
        public override SyntaxNode? VisitIdentifierName(IdentifierNameSyntax node)
        {
            var sym = model.GetSymbolInfo(node).Symbol;
            if (sym is not null && map.TryGetValue(sym, out var nn))
                return SyntaxFactory.IdentifierName(nn).WithTriviaFrom(node);
            return base.VisitIdentifierName(node);
        }

        public override SyntaxNode? VisitMethodDeclaration(MethodDeclarationSyntax node) =>
            RenameDeclaration(node, node.Identifier, base.VisitMethodDeclaration, n => model.GetDeclaredSymbol(n), (v, id) => v.WithIdentifier(id));

        public override SyntaxNode? VisitParameter(ParameterSyntax node) =>
            RenameDeclaration(node, node.Identifier, base.VisitParameter, n => model.GetDeclaredSymbol(n), (v, id) => v.WithIdentifier(id));

        public override SyntaxNode? VisitVariableDeclarator(VariableDeclaratorSyntax node) =>
            RenameDeclaration(node, node.Identifier, base.VisitVariableDeclarator, n => model.GetDeclaredSymbol(n), (v, id) => v.WithIdentifier(id));

        public override SyntaxNode? VisitSingleVariableDesignation(SingleVariableDesignationSyntax node) =>
            RenameDeclaration(node, node.Identifier, base.VisitSingleVariableDesignation, n => model.GetDeclaredSymbol(n), (v, id) => v.WithIdentifier(id));

        public override SyntaxNode? VisitForEachStatement(ForEachStatementSyntax node) =>
            RenameDeclaration(node, node.Identifier, base.VisitForEachStatement, n => model.GetDeclaredSymbol(n), (v, id) => v.WithIdentifier(id));

        // Visit children first, then rename this declaration's identifier (preserving its trivia so
        // e.g. `foreach (var xR in ...)` keeps the space before `in`). declaredSymbol is passed per node
        // type so the concrete CSharp GetDeclaredSymbol overload is used.
        private SyntaxNode? RenameDeclaration<T>(
            T node, SyntaxToken identifier, Func<T, SyntaxNode?> baseVisit,
            Func<T, ISymbol?> declaredSymbol, Func<T, SyntaxToken, T> withId)
            where T : SyntaxNode
        {
            var v = (T)baseVisit(node)!;
            var sym = declaredSymbol(node);
            return sym is not null && map.TryGetValue(sym, out var nn)
                ? withId(v, SyntaxFactory.Identifier(nn).WithTriviaFrom(identifier))
                : v;
        }
    }
}
