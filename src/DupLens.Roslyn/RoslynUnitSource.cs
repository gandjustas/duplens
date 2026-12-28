using System.Globalization;
using System.IO.Hashing;
using System.Security.Cryptography;
using DupLens.Core;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace DupLens.Roslyn;

/// <summary>Extracts method-level units and computes M2 fingerprints (shape + content + verification +
/// graph refs). Supports a full pass (ExtractAsync) and a per-project incremental pass (§9): metadata
/// without compilation, then compile-on-demand per changed project. Disposes the workspace on Dispose.</summary>
public sealed class RoslynUnitSource : IUnitSource, IIncrementalSource
{
    // Declaration errors meaning "a type or assembly was not found", i.e. missing packages or projects.
    private static readonly HashSet<string> UnresolvedReferenceIds = new(StringComparer.Ordinal) { "CS0246", "CS0234", "CS0012", "CS0518" };

    private LoadOutcome? _outcome;
    private OpenedSolution? _opened;
    private Dictionary<string, LoadedProjectMeta> _metaByName = new(StringComparer.OrdinalIgnoreCase);

    // ---- full pass (used by --no-cache and as the incremental fallback) ----
    public async Task<UnitBatch> ExtractAsync(ScanOptions options, CancellationToken ct)
    {
        string path = SolutionPath.Resolve(options.Path);
        string rootDir = Path.GetDirectoryName(path)!;

        var outcome = await SolutionLoader.LoadAsync(options, ct);
        _outcome = outcome;

        // Reference-detected test projects were compiled (needed to detect them); under --tests exclude
        // their units are discarded by grouping, so skip extraction. Name-based ones never got compiled.
        var included = outcome.Projects
            .Where(p => options.IncludesProject(p.Name, p.FilePath) && !(p.IsTest && options.Tests == TestsMode.Exclude))
            .ToList();
        var perProject = new (List<ExtractedUnit> Units, int Files, IReadOnlyList<LoadIssue> Issues)[included.Count];
        using (StageClock.Measure("extract-wall"))
            Parallel.For(0, included.Count,
                new ParallelOptions { MaxDegreeOfParallelism = Environment.ProcessorCount, CancellationToken = ct },
                i =>
                {
                    var project = included[i];
                    using (StageClock.Measure("extract"))
                    {
                        var (projectUnits, files) = ExtractUnits(project.Compilation, project.Name, project.Tfm, project.IsTest, rootDir, options, ct);
                        perProject[i] = (projectUnits, files, UnresolvedReferences(project.Compilation, project.Name, ct));
                    }
                });

        var units = new List<ExtractedUnit>();
        var issues = outcome.LoadIssues.ToList();
        int filesAnalyzed = 0;
        foreach (var (projectUnits, files, projectIssues) in perProject)
        {
            units.AddRange(projectUnits);
            filesAnalyzed += files;
            issues.AddRange(projectIssues);
        }

        var projRefs = outcome.Projects
            .GroupBy(p => p.Name, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => (IReadOnlyList<string>)g.First().ProjectReferences, StringComparer.OrdinalIgnoreCase);
        var linkedSources = outcome.Projects
            .GroupBy(p => p.Name, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => (IReadOnlyList<string>)g.First().LinkedSourceDirs, StringComparer.OrdinalIgnoreCase);

        return new UnitBatch(units, filesAnalyzed, included.Count, outcome.LoaderUsed, false,
            [], outcome.LoadDiagnostics, projRefs, linkedSources, issues, outcome.Projects.Select(p => p.FilePath).ToList(),
            outcome.Projects.SelectMany(p => p.Compilation.SyntaxTrees).Select(t => t.FilePath)
                .Where(Path.IsPathFullyQualified).Distinct(StringComparer.Ordinal).ToList(), // generators give relative paths
            outcome.LoadInputs, outcome.BuildOutputs);
    }

    // ---- incremental pass (§9) ----
    public async Task<SolutionMetadata> GetMetadataAsync(ScanOptions opts, CancellationToken ct)
    {
        _opened = await SolutionLoader.OpenAsync(opts, ct);
        _metaByName = _opened.Projects.ToDictionary(m => m.Name, StringComparer.OrdinalIgnoreCase);

        var list = new List<ProjectMetadata>();
        using (StageClock.Measure("metadata:file-hashes"))
        {
            // The same few hundred assemblies serve all projects.
            var stamps = new FileStamp();
            var assemblies = _opened.Solution.Projects.SelectMany(AssembliesOf).OfType<string>().Distinct(StringComparer.OrdinalIgnoreCase)
                .AsParallel().WithCancellation(ct).ToDictionary(f => f, stamps.Of, StringComparer.OrdinalIgnoreCase);
            foreach (var m in _opened.Projects)
            {
                ct.ThrowIfCancellationRequested();
                var proj = _opened.Solution.Projects.FirstOrDefault(p => p.Name == m.Name);
                var fileHashes = new Dictionary<string, string>(StringComparer.Ordinal);
                if (proj is not null)
                    foreach (var doc in proj.Documents)
                    {
                        if (doc.FilePath is null || !File.Exists(doc.FilePath)) continue;
                        fileHashes[doc.FilePath] = Convert.ToHexString(SHA256.HashData(await File.ReadAllBytesAsync(doc.FilePath, ct)));
                    }
                list.Add(new ProjectMetadata(m.Name, m.FilePath, m.Tfm, m.IsTestByName, m.ProjectReferences, fileHashes, m.LinkedSourceDirs,
                    proj is null ? "" : BuildContext(proj, assemblies)));
            }
        }
        return new SolutionMetadata(list, _opened.LoadIssues, _opened.LoadDiagnostics, SolutionLoader.LoadInputsOf(_opened.Solution),
            SolutionLoader.BuildOutputsOf(_opened.Solution));
    }

    public async Task<ProjectUnits> ExtractProjectAsync(string projectName, ScanOptions opts, CancellationToken ct)
    {
        if (_opened is null) throw new InvalidOperationException("GetMetadataAsync must be called first.");
        var proj = _opened.Solution.Projects.First(p => p.Name == projectName);
        Compilation comp;
        using (StageClock.Measure("load:compile"))
            comp = await proj.GetCompilationAsync(ct)
                   ?? throw new InvalidOperationException($"No compilation for {projectName}.");
        var meta = _metaByName[projectName];
        bool isTest = UnitFilters.IsTestProject(meta.Name, comp);
        List<ExtractedUnit> units = [];
        int files = 0;
        IReadOnlyList<LoadIssue> issues = [];
        if (opts.Tests != TestsMode.Exclude || !isTest)
        {
            string rootDir = Path.GetDirectoryName(SolutionPath.Resolve(opts.Path))!;
            using (StageClock.Measure("extract"))
                (units, files) = ExtractUnits(comp, proj.Name, meta.Tfm, isTest, rootDir, opts, ct);
            issues = UnresolvedReferences(comp, proj.Name, ct);
        }
        string apiHash;
        using (StageClock.Measure("public-api-hash"))
            apiHash = PublicApi.Hash(comp);
        return new ProjectUnits(projectName, meta.Tfm, isTest, apiHash, units, files, issues);
    }

    public void Dispose()
    {
        _opened?.Workspace.Dispose();
        _outcome?.Workspace?.Dispose();
    }

    // ---- shared extraction ----
    /// <summary>References and generators. A path is null when Roslyn has only a name.</summary>
    private static IEnumerable<string?> AssembliesOf(Project project) =>
        project.MetadataReferences.Select(r => (r as PortableExecutableReference)?.FilePath).Concat(project.AnalyzerReferences.Select(r => r.FullPath));

    /// <summary>Another version of a package has another path, but a library beside the solution is replaced in place.</summary>
    private static string BuildContext(Project project, Dictionary<string, string> assemblies)
    {
        var parse = project.ParseOptions as CSharpParseOptions;
        var compile = project.CompilationOptions as CSharpCompilationOptions;
        return string.Join('\n',
            [
                $"lang={parse?.LanguageVersion}|nullable={compile?.NullableContextOptions}|unsafe={compile?.AllowUnsafe}",
                "symbols=" + string.Join(';', (parse?.PreprocessorSymbolNames ?? []).Order(StringComparer.Ordinal)),
                .. AssembliesOf(project).OfType<string>().Select(f => $"{f}={assemblies[f]}").Order(StringComparer.Ordinal),
            ]);
    }

    /// <summary>Unbound types silently weaken content signatures and API sets, so they count as an
    /// incomplete load. Only declarations and usings are checked: bodies would cost a full compile.</summary>
    private static IReadOnlyList<LoadIssue> UnresolvedReferences(Compilation comp, string projectName, CancellationToken ct)
    {
        using var _ = StageClock.Measure("load:unresolved-check");
        var errors = comp.GetDeclarationDiagnostics(ct).Where(d => UnresolvedReferenceIds.Contains(d.Id)).ToList();
        if (errors.Count == 0) return [];
        return [new LoadIssue(LoadIssueKind.UnresolvedReferences,
            errors[0].GetMessage(CultureInfo.InvariantCulture).TrimEnd('.'), projectName, LoadIssueCode.Unresolved, errors.Count)];
    }

    private static (List<ExtractedUnit> Units, int Files) ExtractUnits(
        Compilation comp, string projectName, string tfm, bool isTest, string rootDir, ScanOptions opts, CancellationToken ct)
    {
        var units = new List<ExtractedUnit>();
        int files = 0;
        foreach (var tree in comp.SyntaxTrees)
        {
            ct.ThrowIfCancellationRequested();
            string filePath = tree.FilePath;
            if (string.IsNullOrEmpty(filePath)) continue;
            string rel = Path.GetRelativePath(rootDir, filePath);
            if (Glob.IsMatchAny(rel, Glob.DefaultExcludes) || Glob.IsMatchAny(rel, opts.Excludes)) continue;

            var root = tree.GetRoot(ct);
            if (HasAutoGeneratedHeader(root)) continue;
            var model = comp.GetSemanticModel(tree);
            var bindings = new SymbolBindingCache(model);
            var owners = new Dictionary<TypeDeclarationSyntax, (Hash128 Hash, int Tokens)>();
            files++;

            foreach (var node in root.DescendantNodes())
            {
                if (!TryGetUnitKind(node, out var kind)) continue;
                var symbol = model.GetDeclaredSymbol(node, ct);
                if (symbol is null) continue;
                if (UnitFilters.IsGeneratedCode(symbol)) continue;
                if (UnitFilters.IsEfScaffold(symbol.ContainingType)) continue;

                var norm = ShapeNormalizer.Normalize(node, model, bindings);
                if (norm.TokenCount < opts.MinTokens && norm.StatementCount < opts.MinStatements) continue;

                var (contentSig, apiSet, refs) = ContentAnalyzer.Analyze(node, model, bindings);
                var (behavior, behaviorSig) = BehaviorAnalyzer.Analyze(node, model);
                var lineSpan = tree.GetLineSpan(node.Span, ct);
                string symbolKey = DocumentationCommentId.CreateDeclarationId(symbol) ?? $"{filePath}#{node.SpanStart}";
                var info = new UnitInfo(
                    filePath, projectName, tfm, symbolKey, kind,
                    symbol.ContainingType?.ToDisplayString() ?? "", symbol.Name,
                    node.SpanStart, node.Span.End,
                    lineSpan.StartLinePosition.Line + 1, lineSpan.EndLinePosition.Line + 1,
                    norm.TokenCount, norm.StatementCount, isTest);
                string canonicalText = "";
                Hash128 canonicalHash = default;
                if (opts.Semantic && symbol is IMethodSymbol method)
                    (canonicalText, canonicalHash) = CanonicalRenderer.Render(method, norm.Tokens, apiSet);
                var (ownerHash, ownerTokens) = OwnerText(node, owners);
                units.Add(new ExtractedUnit(info, norm.RawTokenHash, norm.ShapeHash, norm.ShapeHashP,
                    ContentSig: contentSig, Tokens: norm.Tokens, SubtreeBag: norm.SubtreeBag,
                    Fps: Winnowing.Compute(norm.Tokens), ApiSet: apiSet, Refs: refs,
                    CanonicalText: canonicalText, CanonicalHash: canonicalHash,
                    IsFrameworkTemplate: IsFrameworkTemplate(symbol),
                    Behavior: behavior, BehaviorSig: behaviorSig,
                    WalkSig: opts.Semantic ? BehaviorAnalyzer.WalkSignature(node, model) : default,
                    OwnerHash: ownerHash, OwnerTokens: ownerTokens));
            }
        }
        return (units, files);
    }

    /// <summary>Tokens of the type around the method, so that a class copied as a whole is recognizable even
    /// when most of its members are too short to become units. A part of a partial type proves nothing.</summary>
    private static (Hash128 Hash, int Tokens) OwnerText(SyntaxNode node, Dictionary<TypeDeclarationSyntax, (Hash128, int)> known)
    {
        if (node.FirstAncestorOrSelf<TypeDeclarationSyntax>() is not { } type || type.Modifiers.Any(SyntaxKind.PartialKeyword)) return default;
        if (known.TryGetValue(type, out var text)) return text;
        var hasher = new XxHash128();
        int tokens = 0;
        foreach (var token in type.DescendantTokens())
        {
            hasher.Append(System.Text.Encoding.UTF8.GetBytes(token.Text + "\n"));
            tokens++;
        }
        return known[type] = (Hash128.FromBytes(hasher.GetHashAndReset()), tokens);
    }

    private static bool TryGetUnitKind(SyntaxNode node, out UnitKind kind)
    {
        switch (node)
        {
            case MethodDeclarationSyntax: kind = UnitKind.Method; return true;
            case ConstructorDeclarationSyntax: kind = UnitKind.Constructor; return true;
            case AccessorDeclarationSyntax a when a.Body is not null || a.ExpressionBody is not null:
                kind = UnitKind.Accessor; return true;
            case LocalFunctionStatementSyntax: kind = UnitKind.LocalFunction; return true;
            case OperatorDeclarationSyntax: kind = UnitKind.Operator; return true;
            case ConversionOperatorDeclarationSyntax: kind = UnitKind.Conversion; return true;
            default: kind = default; return false;
        }
    }

    private static bool HasAutoGeneratedHeader(SyntaxNode root)
    {
        string head = root.GetLeadingTrivia().ToFullString();
        if (head.Length > 2000) head = head[..2000];
        return head.Contains("auto-generated", StringComparison.OrdinalIgnoreCase);
    }

    // Well-known framework members whose override is an expected "flat" template (Roslyn analyzers,
    // object protocol, EF/ASP.NET hooks) — identical overrides across types are not refactoring debt.
    private static readonly HashSet<string> FrameworkTemplateNames = new(StringComparer.Ordinal)
    {
        "Initialize", "Dispose", "Equals", "GetHashCode", "ToString",
        "Configure", "OnConfiguring", "OnModelCreating",
    };

    private static bool IsFrameworkTemplate(ISymbol symbol) =>
        symbol is IMethodSymbol { IsOverride: true } m &&
        (FrameworkTemplateNames.Contains(m.Name) ||
         (m.OverriddenMethod is { } ob && FrameworkTemplateNames.Contains(ob.Name)));
}
