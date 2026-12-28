using Buildalyzer;
using Buildalyzer.Environment;
using Buildalyzer.Workspaces;
using DupLens.Core;
using Microsoft.CodeAnalysis;

namespace DupLens.Roslyn;

/// <summary>Fallback loader: a Buildalyzer design-time build per project. Like MSBuildWorkspace it also loads
/// projects referenced from outside the solution and binds project references to source, not to built DLLs.</summary>
internal sealed class BuildalyzerLoader(LoadLog log, CancellationToken ct)
{
    private sealed record Node(string Path, string Name, IAnalyzerResult Best);

    // Target framework matters: a net8.0 project must not bind to the net10.0 build of its dependency.
    private readonly Dictionary<string, IAnalyzerResult> _byOutput = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<IAnalyzerResult, Compilation?> _compilations = new(ReferenceEqualityComparer.Instance);

    /// <summary>As in <see cref="SolutionLoader.LoadInputsOf"/>, with the projects that did not load.</summary>
    public HashSet<string> LoadInputs { get; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>As in <see cref="SolutionLoader.BuildOutputsOf"/>, with the assemblies replaced by sources.</summary>
    public HashSet<string> BuildOutputs { get; } = new(StringComparer.OrdinalIgnoreCase);

    public async Task<List<LoadedProject>> LoadAsync(string path, ScanOptions opts)
    {
        var nodes = BuildAll(path, opts);
        var loaded = nodes.Select(n => (n.Path, n.Name)).ToList();
        var result = new List<LoadedProject>();
        foreach (var node in nodes)
        {
            try
            {
                if (await CompileAsync(node.Best) is not { } compilation)
                {
                    Skip(node.Name, LoadIssueCode.NoCompilation);
                    continue;
                }
                result.Add(new LoadedProject(node.Name, node.Path, node.Best.TargetFramework ?? "unknown", compilation,
                    UnitFilters.IsTestProject(node.Name, compilation), SolutionLoader.ProjectReferencesOf(node.Path, loaded),
                    SolutionLoader.LinkedSourceDirsOf(node.Path)));
            }
            catch (Exception ex) when (!ct.IsCancellationRequested)
            {
                Skip(node.Name, LoadIssueCode.BuildalyzerFailed, ex.Message);
            }
        }
        return result;
    }

    /// <summary>Design-time builds of the requested projects and everything they reference. With --tests exclude,
    /// name-based test projects are built only when production code references them.</summary>
    private List<Node> BuildAll(string path, ScanOptions opts)
    {
#pragma warning disable CS0618 // Buildalyzer 9 marks the string overloads obsolete in favor of IOPath
        bool isSolution = Path.GetExtension(path).ToLowerInvariant() is ".sln" or ".slnx";
        var manager = isSolution ? new AnalyzerManager(path) : new AnalyzerManager();
        var order = isSolution ? manager.Projects.Values.Select(p => p.ProjectFile.Path.ToString()).ToList() : [path];
        order.RemoveAll(p => !IsCSharp(p));

        var queue = new Queue<string>(order.Where(p => opts.Tests != TestsMode.Exclude || !UnitFilters.IsTestProjectName(NameOf(p))));
        var seen = new HashSet<string>(queue, StringComparer.OrdinalIgnoreCase);
        var nodes = new Dictionary<string, Node>(StringComparer.OrdinalIgnoreCase);
        while (queue.TryDequeue(out string? projectPath))
        {
            ct.ThrowIfCancellationRequested();
            string name = NameOf(projectPath);
            LoadInputs.Add(projectPath);
            try
            {
                var analyzer = manager.GetProject(projectPath) ?? throw new InvalidOperationException($"Buildalyzer could not load {projectPath}.");
                List<IAnalyzerResult> results;
                using (StageClock.Measure("load:buildalyzer"))
                    results = Build(analyzer);
                if (results.Count == 0)
                {
                    Skip(name, LoadIssueCode.BuildalyzerNoOptions);
                    continue;
                }
                foreach (var result in results)
                {
                    foreach (string property in new[] { "TargetPath", "TargetRefPath" })
                        if (result.GetProperty(property) is { Length: > 0 } output)
                            _byOutput.TryAdd(Path.GetFullPath(output, Path.GetDirectoryName(projectPath)!), result);
                    foreach (string reference in result.ProjectReferences.Select(r => Path.GetFullPath(r.ToString()!)))
                        if (IsCSharp(reference) && seen.Add(reference))
                            queue.Enqueue(reference);
                }
                nodes[projectPath] = new Node(projectPath, name,
                    results.OrderByDescending(r => SolutionLoader.TfmRank(r.TargetFramework ?? "")).First());
            }
            catch (Exception ex) when (!ct.IsCancellationRequested)
            {
                Skip(name, LoadIssueCode.BuildalyzerFailed, ex.Message);
            }
        }
#pragma warning restore CS0618
        // Solution order first, then projects found only through references.
        return [.. order.Where(nodes.ContainsKey).Select(p => nodes[p]), .. nodes.Values.Where(n => !order.Contains(n.Path, StringComparer.OrdinalIgnoreCase))];
    }

    /// <summary>One result per target framework. The outer build of a multi-target project has no Compile target
    /// and only reveals the frameworks, so each is then built separately. They reuse the outer restore: restoring
    /// for a single framework would overwrite project.assets.json.</summary>
    private static List<IAnalyzerResult> Build(IProjectAnalyzer analyzer)
    {
        static List<IAnalyzerResult> WithSources(IEnumerable<IAnalyzerResult> results) => results.Where(r => r.SourceFiles.Length > 0).ToList();

        var results = analyzer.Build(DesignTimeOptions(restore: true)).ToList();
        var compiled = WithSources(results);
        if (compiled.Count > 0) return compiled;
        return results.Select(r => r.TargetFramework).OfType<string>().Where(t => t.Length > 0).Distinct(StringComparer.OrdinalIgnoreCase)
            .SelectMany(t => WithSources(analyzer.Build(t, DesignTimeOptions(restore: false)))).ToList();
    }

    /// <summary>Buildalyzer runs Clean and Build by default, and Clean deletes the user's build output. Compile
    /// writes nothing to bin; NonExistentFile (as in Visual Studio) makes CoreCompile run even when up to date.</summary>
    private static EnvironmentOptions DesignTimeOptions(bool restore)
    {
        var options = new EnvironmentOptions { Restore = restore };
        options.TargetsToBuild.Clear();
        options.TargetsToBuild.Add("Compile");
        options.GlobalProperties["NonExistentFile"] = Path.Combine("__NonExistentSubDir__", "__NonExistentFile__");
        return options;
    }

    private async Task<Compilation?> CompileAsync(IAnalyzerResult result)
    {
        if (_compilations.TryGetValue(result, out var known)) return known;
        _compilations[result] = null; // also stops a reference cycle

        var fromSource = new List<MetadataReference>();
        var replaced = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (string reference in result.References.Select(r => Path.GetFullPath(r.ToString()!)))
            if (_byOutput.TryGetValue(reference, out var dependency) && await CompileAsync(dependency) is { } compiled)
            {
                fromSource.Add(compiled.ToMetadataReference());
                replaced.Add(reference);
            }

        using var workspace = result.GetWorkspace();
        BuildOutputs.UnionWith(SolutionLoader.BuildOutputsOf(workspace.CurrentSolution));
        BuildOutputs.UnionWith(replaced);
        LoadInputs.UnionWith(SolutionLoader.LoadInputsOf(workspace.CurrentSolution)
            .Concat(result.References.Select(r => r.ToString()!).Where(Path.IsPathFullyQualified)) // the workspace drops missing ones
            .Where(f => !replaced.Contains(Path.GetFullPath(f))));
        if (workspace.CurrentSolution.Projects.FirstOrDefault() is not { } project) return null;
        // Replaced before compiling, so that source generators see the referenced types too.
        project = project.WithMetadataReferences(project.MetadataReferences
            .Where(r => r is not PortableExecutableReference { FilePath: { } file } || !replaced.Contains(Path.GetFullPath(file)))
            .Concat(fromSource));
        using (StageClock.Measure("load:compile"))
            return _compilations[result] = await project.GetCompilationAsync(ct);
    }

    private void Skip(string project, LoadIssueCode reason, string detail = "") =>
        log.Issues.Add(new LoadIssue(LoadIssueKind.ProjectSkipped, detail, project, reason));

    private static string NameOf(string projectPath) => Path.GetFileNameWithoutExtension(projectPath);
    private static bool IsCSharp(string projectPath) => Path.GetExtension(projectPath).Equals(".csproj", StringComparison.OrdinalIgnoreCase);
}
