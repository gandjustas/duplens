using System.Globalization;
using System.Text.RegularExpressions;
using System.Xml.Linq;
using DupLens.Core;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.MSBuild;

namespace DupLens.Roslyn;

public sealed record LoadedProject(
    string Name, string FilePath, string Tfm, Compilation Compilation, bool IsTest,
    IReadOnlyList<string> ProjectReferences, IReadOnlyList<string> LinkedSourceDirs);

public sealed record LoadOutcome(
    IReadOnlyList<LoadedProject> Projects,
    string LoaderUsed,
    IReadOnlyList<LoadIssue> LoadIssues,
    IReadOnlyList<string> LoadDiagnostics,
    IDisposable? Workspace = null,   // keeps compilations alive; the caller disposes it
    IReadOnlyList<string>? LoadInputs = null,
    IReadOnlyList<string>? BuildOutputs = null);

/// <summary>An opened solution (MSBuild) with per-project metadata but no compilations yet (§9 incremental).</summary>
public sealed record OpenedSolution(
    Solution Solution, IDisposable Workspace, IReadOnlyList<LoadedProjectMeta> Projects,
    IReadOnlyList<LoadIssue> LoadIssues, IReadOnlyList<string> LoadDiagnostics);

public sealed record LoadedProjectMeta(
    string Name, string FilePath, string Tfm, bool IsTestByName, IReadOnlyList<string> ProjectReferences,
    IReadOnlyList<string> LinkedSourceDirs);

/// <summary>
/// Loads compilations. Primary: MSBuildWorkspace (Roslyn ≥4.9 locates the SDK itself; 5.x runs MSBuild
/// in an out-of-proc BuildHost). Fallback: Buildalyzer design-time build → AdhocWorkspace.
/// Multi-target: one TFM per project (the highest); units are file/span-based so no cross-TFM duplicates.
/// </summary>
public static class SolutionLoader
{
    public static async Task<LoadOutcome> LoadAsync(ScanOptions opts, CancellationToken ct)
    {
        string path = SolutionPath.Resolve(opts.Path);
        var log = new LoadLog();

        if (opts.Loader != LoaderKind.Buildalyzer)
        {
            try
            {
                var (projects, workspace) = await LoadMsBuildAsync(path, opts, log, ct);
                return new LoadOutcome(projects, "msbuild", log.Issues, log.Diagnostics, workspace,
                    LoadInputsOf(workspace.CurrentSolution), BuildOutputsOf(workspace.CurrentSolution));
            }
            catch (Exception ex) when (opts.Loader == LoaderKind.Auto && !ct.IsCancellationRequested)
            {
                // Buildalyzer reloads everything, so MSBuildWorkspace project failures no longer apply.
                log.Issues.Clear();
                log.Issues.Add(new LoadIssue(LoadIssueKind.LoaderFallback, ex.Message, Code: LoadIssueCode.Fallback));
            }
        }

        var buildalyzer = new BuildalyzerLoader(log, ct);
        return new LoadOutcome(await buildalyzer.LoadAsync(path, opts), "buildalyzer", log.Issues, log.Diagnostics, LoadInputs: buildalyzer.LoadInputs.ToList(),
            BuildOutputs: buildalyzer.BuildOutputs.ToList());
    }

    /// <summary>References, generators and generated or missing sources: a restore or a build changes them, not the user.</summary>
    internal static List<string> LoadInputsOf(Solution solution)
    {
        var files = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var project in solution.Projects)
        {
            files.UnionWith(project.MetadataReferences.OfType<PortableExecutableReference>().Select(r => r.FilePath).OfType<string>());
            files.UnionWith(project.AnalyzerReferences.Select(r => r.FullPath).OfType<string>());
            files.UnionWith(project.Documents.Select(d => d.FilePath).OfType<string>().Where(IsMadeByBuild));
        }
        files.RemoveWhere(f => !Path.IsPathFullyQualified(f));
        return files.ToList();
    }

    /// <summary>What a build makes of the loaded projects. Other projects refer to their sources, so the assemblies say nothing
    /// new. One that is referred to as a file is among <see cref="LoadInputsOf"/> as well.</summary>
    internal static List<string> BuildOutputsOf(Solution solution) =>
        solution.Projects.Select(p => p.CompilationOutputInfo.AssemblyPath).OfType<string>().Where(Path.IsPathFullyQualified)
            .Distinct(StringComparer.OrdinalIgnoreCase).ToList();

    /// <summary>AssemblyAttributes.cs is the same for every project of a framework, but may be rewritten by any build.</summary>
    internal static bool IsMadeByBuild(string source) => !source.EndsWith("AssemblyAttributes.cs", StringComparison.OrdinalIgnoreCase) &&
        (source.Split('/', '\\').Contains("obj", StringComparer.OrdinalIgnoreCase) || !File.Exists(source));

    /// <summary>Opens the solution via MSBuild without compiling projects (§9 incremental path).
    /// Throws if MSBuild cannot load — callers fall back to full extraction.</summary>
    public static async Task<OpenedSolution> OpenAsync(ScanOptions opts, CancellationToken ct)
    {
        var log = new LoadLog();
        var (workspace, selected) = await OpenWorkspaceAsync(SolutionPath.Resolve(opts.Path), log, ct);
        var metas = selected.Select(p => new LoadedProjectMeta(p.Project.Name, p.Project.FilePath!, p.Tfm,
            UnitFilters.IsTestProjectName(p.Project.Name), p.References, LinkedSourceDirsOf(p.Project.FilePath!))).ToList();
        return new OpenedSolution(workspace.CurrentSolution, workspace, metas, log.Issues, log.Diagnostics);
    }

    /// <summary>MSBuildWorkspace also fails on .fsproj/.sqlproj/… — DupLens analyzes C# only, so a message
    /// that names project files but no .csproj is not an incomplete load.</summary>
    public static bool IsAboutOtherLanguage(string message)
    {
        var projects = Regex.Matches(message, @"\.\w*proj\b", RegexOptions.NonBacktracking | RegexOptions.IgnoreCase)
            .Select(m => m.Value).ToList();
        return projects.Count > 0 && !projects.Contains(".csproj", StringComparer.OrdinalIgnoreCase);
    }

    /// <summary>Warnings about packages and project setup that leave the compilation complete. MSBuildWorkspace reports
    /// them as failures without a code or severity, and the text is localized, so each is known by the link or
    /// property name in it: known vulnerabilities (NU1901–NU1904), package source mapping (NU1507), Razor support.</summary>
    public static bool IsHarmlessWarning(string message) => HarmlessMarks.Any(mark => message.Contains(mark, StringComparison.OrdinalIgnoreCase));

    private static readonly string[] HarmlessMarks =
        ["https://github.com/advisories/", "https://aka.ms/nuget-package-source-mapping", "AddRazorSupportForMvc"];

    private sealed record SelectedProject(Project Project, string Tfm, IReadOnlyList<string> References);

    /// <summary>Opens the workspace and picks one TFM per C# project file (the highest).</summary>
    private static async Task<(MSBuildWorkspace Workspace, List<SelectedProject> Projects)> OpenWorkspaceAsync(
        string path, LoadLog log, CancellationToken ct)
    {
        var workspace = MSBuildWorkspace.Create();
        try
        {
            workspace.RegisterWorkspaceFailedHandler(e => log.Add(e.Diagnostic));
            using (StageClock.Measure("load:msbuild-open"))
            {
                if (Path.GetExtension(path).ToLowerInvariant() is ".sln" or ".slnx")
                    await workspace.OpenSolutionAsync(path, cancellationToken: ct);
                else
                    await workspace.OpenProjectAsync(path, cancellationToken: ct);
            }

            var projects = workspace.CurrentSolution.Projects
                .Where(p => p.Language == LanguageNames.CSharp && p.FilePath is not null)
                .GroupBy(p => p.FilePath!, StringComparer.OrdinalIgnoreCase)
                .Select(g => g.Select(p => (Project: p, Tfm: TfmOf(p))).OrderByDescending(x => TfmRank(x.Tfm)).First())
                .ToList();
            if (projects.Count == 0)
                throw new InvalidOperationException("MSBuildWorkspace opened 0 C# projects.");
            var loaded = projects.Select(p => (p.Project.FilePath!, p.Project.Name)).ToList();
            var nameByPath = loaded.ToDictionary(p => p.Item1, p => p.Name, StringComparer.OrdinalIgnoreCase);
            var evaluated = projects.ToDictionary(p => p.Project.Name, p => (IReadOnlyList<string>)p.Project.ProjectReferences
                .Select(r => workspace.CurrentSolution.GetProject(r.ProjectId)?.FilePath).OfType<string>()
                .Select(path => nameByPath.GetValueOrDefault(path)).OfType<string>().Distinct(StringComparer.OrdinalIgnoreCase).ToList(),
                StringComparer.OrdinalIgnoreCase);
            var declared = projects.ToDictionary(p => p.Project.Name, p => ProjectReferencesOf(p.Project.FilePath!, loaded), StringComparer.OrdinalIgnoreCase);
            var references = ProjectGraph.Direct(evaluated, declared);
            return (workspace, projects.Select(p => new SelectedProject(p.Project, p.Tfm, references[p.Project.Name])).ToList());
        }
        catch
        {
            workspace.Dispose();
            throw;
        }
    }

    private static async Task<(List<LoadedProject> Projects, MSBuildWorkspace Workspace)> LoadMsBuildAsync(
        string path, ScanOptions opts, LoadLog log, CancellationToken ct)
    {
        var (workspace, selected) = await OpenWorkspaceAsync(path, log, ct);
        try
        {
            // --tests exclude: name-based test projects that nothing analyzed depends on are not compiled
            // at all (their units would be discarded by grouping anyway).
            var toCompile = Enumerable.Range(0, selected.Count).ToList();
            if (opts.Tests == TestsMode.Exclude)
            {
                var reachable = ProjectGraph.ReachableFromProduction(selected.Select(s =>
                    (s.Project.Name, UnitFilters.IsTestProjectName(s.Project.Name), s.References)));
                toCompile.RemoveAll(i => !reachable.Contains(selected[i].Project.Name));
            }

            var compilations = new Compilation?[selected.Count];
            using (StageClock.Measure("load:compile-wall"))
                await Parallel.ForEachAsync(toCompile,
                    new ParallelOptions { MaxDegreeOfParallelism = Environment.ProcessorCount, CancellationToken = ct },
                    async (i, token) =>
                    {
                        using (StageClock.Measure("load:compile"))
                            compilations[i] = await selected[i].Project.GetCompilationAsync(token);
                    });

            var result = new List<LoadedProject>();
            foreach (int i in toCompile)
            {
                var (project, tfm, references) = selected[i];
                if (compilations[i] is { } compilation)
                    result.Add(new LoadedProject(project.Name, project.FilePath!, tfm, compilation,
                        UnitFilters.IsTestProject(project.Name, compilation), references, LinkedSourceDirsOf(project.FilePath!)));
                else
                    log.Issues.Add(new LoadIssue(LoadIssueKind.ProjectSkipped, "", project.Name, LoadIssueCode.NoCompilation));
            }
            return (result, workspace);
        }
        catch
        {
            workspace.Dispose();
            throw;
        }
    }

    /// <summary>ProjectReference items as written in the csproj, as names of loaded projects. Buildalyzer has nothing better.</summary>
    internal static IReadOnlyList<string> ProjectReferencesOf(string csprojPath, IReadOnlyList<(string Path, string Name)> loaded)
    {
        try
        {
            var includes = XDocument.Load(csprojPath).Descendants("ProjectReference")
                .Select(e => e.Attribute("Include")?.Value).OfType<string>().Where(v => v.Length > 0);
            return ProjectGraph.ResolveReferences(csprojPath, includes, loaded);
        }
        catch { return []; }
    }

    /// <summary>Shared source folders linked via &lt;Compile Include="..\Shared\…" Link="…"&gt; (A8):
    /// normalized directories outside the project directory that the project links source from.</summary>
    internal static List<string> LinkedSourceDirsOf(string csprojPath)
    {
        try
        {
            var projDir = Path.GetDirectoryName(Path.GetFullPath(csprojPath))!;
            var xml = XDocument.Load(csprojPath);
            var dirs = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var e in xml.Descendants("Compile"))
            {
                if (e.Attribute("Link") is null) continue;
                var include = e.Attribute("Include")?.Value;
                if (string.IsNullOrEmpty(include)) continue;
                var rel = include!.Replace('\\', '/');
                int wild = rel.IndexOfAny(['*', '?']);
                if (wild >= 0) rel = rel[..wild];
                var dir = Path.GetDirectoryName(Path.GetFullPath(Path.Combine(projDir, rel)));
                if (dir is null) continue;
                dir = dir.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
                if (!dir.StartsWith(projDir, StringComparison.OrdinalIgnoreCase))
                    dirs.Add(dir);
            }
            return dirs.ToList();
        }
        catch { return []; }
    }

    private static string TfmOf(Project project)
    {
        var m = Regex.Match(project.Name, @"\((?<tfm>net[^)]+)\)\s*$", RegexOptions.NonBacktracking);
        if (m.Success) return m.Groups["tfm"].Value;
        try
        {
            var xml = XDocument.Load(project.FilePath!);
            var tf = xml.Descendants("TargetFramework").FirstOrDefault()?.Value;
            var tfs = xml.Descendants("TargetFrameworks").FirstOrDefault()?.Value;
            return tf ?? tfs?.Split(';').Select(t => t.Trim()).OrderByDescending(TfmRank).First() ?? "unknown";
        }
        catch { return "unknown"; }
    }

    /// <summary>Orders target frameworks from old to new: .NET Standard, .NET Framework, .NET Core, .NET 5+.
    /// Framework monikers have no dot, so "net48" is 4.8 and "net472" is 4.7.2, not versions 48 and 472.</summary>
    public static double TfmRank(string tfm)
    {
        var m = Regex.Match(tfm, @"^(?<family>netstandard|netcoreapp|net)(?<major>\d+)(?:\.(?<minor>\d+))?",
            RegexOptions.NonBacktracking | RegexOptions.IgnoreCase);
        if (!m.Success) return 0;
        string family = m.Groups["family"].Value.ToUpperInvariant(), major = m.Groups["major"].Value;
        var minor = m.Groups["minor"];
        if (family == "NET" && !minor.Success)
            return 2000 + double.Parse($"{major[0]}.{major[1..]}0", CultureInfo.InvariantCulture);
        double version = double.Parse(major, CultureInfo.InvariantCulture)
            + (minor.Success ? double.Parse(minor.Value, CultureInfo.InvariantCulture) / 100 : 0);
        return version + family switch { "NETSTANDARD" => 1000, "NETCOREAPP" => 3000, _ => 4000 };
    }
}

/// <summary>Problems met while loading. MSBuildWorkspace may report from several threads.</summary>
internal sealed class LoadLog
{
    public List<LoadIssue> Issues { get; } = [];
    public List<string> Diagnostics { get; } = [];

    public void Add(WorkspaceDiagnostic diagnostic)
    {
        lock (Diagnostics)
        {
            Diagnostics.Add($"{diagnostic.Kind}: {diagnostic.Message}");
            if (diagnostic.Kind == WorkspaceDiagnosticKind.Failure && !SolutionLoader.IsAboutOtherLanguage(diagnostic.Message) &&
                !SolutionLoader.IsHarmlessWarning(diagnostic.Message))
                Issues.Add(new LoadIssue(LoadIssueKind.WorkspaceFailure, diagnostic.Message));
        }
    }
}
