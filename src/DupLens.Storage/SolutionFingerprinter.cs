using System.Security.Cryptography;
using System.Text;
using DupLens.Core;

namespace DupLens.Storage;

/// <summary>
/// Whole-solution fingerprint for the M0 cache: the scanned solution or project + hashes of all source/project
/// assets in the folders its build reads (<see cref="BuildInputs"/>) + sources of the last scan with their folders
/// + extraction options + normalizer version.
/// </summary>
public static class SolutionFingerprinter
{
    private static readonly HashSet<string> SkipDirs = new(StringComparer.OrdinalIgnoreCase)
    {
        "obj", "bin", "node_modules", "packages",
    };

    /// <summary>Large and of no interest beside the projects, but inside a project MSBuild compiles them like any other.</summary>
    private static readonly HashSet<string> OutputDirs = new(StringComparer.OrdinalIgnoreCase) { "artifacts", "TestResults" };

    private static readonly HashSet<string> Extensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".cs", ".csproj", ".sln", ".slnx", ".props", ".targets",
    };

    private static readonly HashSet<string> FileNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "global.json", "nuget.config",
    };

    public static string Compute(ScanOptions opts, string normalizerVersion, IReadOnlyList<string> knownSources) =>
        Compute(opts, normalizerVersion, SavedScan.None with { Sources = knownSources }, null, out _);

    /// <param name="known">What the last saved scan has found out.</param>
    /// <param name="toolset">Installed SDKs. They matter only for an incomplete load.</param>
    /// <param name="uncertain">Not null when files may join the build unnoticed, so an equal fingerprint proves nothing.</param>
    public static string Compute(ScanOptions opts, string normalizerVersion, SavedScan known, Lazy<string?>? toolset, out string? uncertain)
    {
        string path = SolutionPath.Resolve(opts.Path);
        string root = Path.GetDirectoryName(path)!;

        using var agg = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        void Add(string s) => agg.AppendData(Encoding.UTF8.GetBytes(s + "\n"));

        Add("target=" + path); // solutions of one folder share the index, and cached units carry absolute paths
        Add($"v={normalizerVersion}|minTok={opts.MinTokens}|minStmt={opts.MinStatements}|semantic={opts.Semantic}|tests={opts.Tests}|loader={opts.Loader}");
        Add("excludes=" + string.Join(";", (opts.Excludes ?? []).OrderBy(x => x, StringComparer.Ordinal)));
        Add("projects=" + string.Join(";", (opts.Projects ?? []).OrderBy(x => x, StringComparer.Ordinal)));
        if (opts.SolutionProjects is { } filter) Add("filter=" + string.Join(";", filter.OrderBy(x => x, StringComparer.Ordinal)));

        var inputs = new BuildInputs(path, known.Projects);
        uncertain = inputs.Uncertain;
        foreach (string fact in inputs.Outside) Add(fact);
        if (known.Issues.Count > 0) Add("toolset=" + toolset?.Value);
        foreach (string stamp in LoadState.Stamps(known.LoadInputs)) Add(stamp);
        var sources = known.Sources.Where(f => !IsGenerated(f)).ToList();
        var files = new HashSet<string>(inputs.Files.Concat(sources.Where(File.Exists)), StringComparer.OrdinalIgnoreCase);
        void AddFilesOf(string folder) => files.UnionWith(Directory.EnumerateFiles(folder)
            .Where(f => Extensions.Contains(Path.GetExtension(f)) || FileNames.Contains(Path.GetFileName(f))));

        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        // Projects are on top of the stack: the folder around them is walked by looser rules.
        var stack = new Stack<(string Folder, bool InProject)>(inputs.Folders.Where(f => f.Value)
            .Select(f => (f.Key, InProject: inputs.ProjectFolders.Contains(f.Key))).OrderBy(f => f.InProject));
        while (stack.Count > 0)
        {
            var (dir, inProject) = stack.Pop();
            if (!seen.Add(dir)) continue;
            foreach (var sub in Directory.EnumerateDirectories(dir))
                if (Path.GetFileName(sub) is var name && !SkipDirs.Contains(name) && !name.StartsWith('.') && (inProject || !OutputDirs.Contains(name)))
                    stack.Push((sub, inProject));
            AddFilesOf(dir);
        }
        foreach (string folder in inputs.Folders.Keys.Concat(sources.Select(f => Path.GetDirectoryName(f)!)).Distinct(StringComparer.OrdinalIgnoreCase))
            if (!seen.Contains(folder) && Directory.Exists(folder)) AddFilesOf(folder);

        foreach (var file in files.OrderBy(f => f, StringComparer.OrdinalIgnoreCase))
        {
            Add(Path.GetRelativePath(root, file));
            using var sha = SHA256.Create();
            using var stream = File.OpenRead(file);
            Add(Convert.ToHexString(sha.ComputeHash(stream)));
        }

        return Convert.ToHexString(agg.GetHashAndReset());
    }

    /// <summary>Written by the build itself, some of them on every build.</summary>
    internal static bool IsGenerated(string file) =>
        file.EndsWith("AssemblyAttributes.cs", StringComparison.OrdinalIgnoreCase) || file.Split('/', '\\').Contains("obj", StringComparer.OrdinalIgnoreCase);
}
