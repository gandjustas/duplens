using System.Text.Json;
using System.Text.RegularExpressions;
using DupLens.Core;

namespace DupLens.Storage;

/// <summary>What the load depends on besides sources and projects. A complete one breaks when a restored package or a
/// referenced assembly goes. An incomplete one may also be repaired by a build, an installed SDK or a file that was
/// missing, so more is watched then, rather too much than too little: a needless change costs one slow scan, an
/// unnoticed one would keep reporting a problem that is gone.</summary>
internal static partial class LoadState
{
    /// <summary>Variables that decide which SDK and which packages MSBuild takes.</summary>
    private static readonly string[] VariablePrefixes = ["DOTNET_ROOT", "DOTNET_MSBUILD_", "NUGET_", "MSBUILD", "VSINSTALLDIR"];

    /// <summary>Folders of an SDK installation with the depth that names versions.</summary>
    private static readonly (string Folder, int Depth)[] SdkFolders = [("sdk", 1), ("shared", 2), ("packs", 2), ("sdk-manifests", 3), ("metadata", 6)];

    /// <summary>Files the load read or did not find, besides those the fingerprint covers.</summary>
    /// <param name="unknown">Not null when the text does not tell where a referenced assembly lies.</param>
    public static List<string> WatchedFiles(ScanOptions options, UnitBatch batch, out string? unknown)
    {
        string solution = SolutionPath.Resolve(options.Path);
        var projects = batch.ProjectFiles ?? [];
        var files = new HashSet<string>(batch.LoadInputs ?? [], StringComparer.OrdinalIgnoreCase);
        bool incomplete = batch.LoadIssues is { Count: > 0 };
        unknown = null;
        if (incomplete)
        {
            // A built project may be what another one was missing.
            files.UnionWith(batch.BuildOutputs ?? []);
            var inputs = new BuildInputs(solution, projects);
            unknown = inputs.UnknownAssembly;
            files.UnionWith(inputs.Assemblies);
            foreach (string message in batch.LoadIssues!.Select(i => i.Detail).Concat(batch.LoadDiagnostics))
                files.UnionWith(PathsIn(message, Path.GetDirectoryName(solution)!));
        }

        var restored = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (string project in projects.Concat(files.Where(f => f.EndsWith(".csproj", StringComparison.OrdinalIgnoreCase))))
            restored.Add(Path.Combine(Path.GetDirectoryName(project)!, "obj"));
        // The folder may be moved, for example by UseArtifactsOutput. Generated sources and the compiled assembly lie in it or deeper.
        foreach (string file in files.Where(IsInObj))
            for (var folder = Directory.GetParent(file); folder is not null && restored.Add(folder.FullName) && !folder.Name.Equals("obj", StringComparison.OrdinalIgnoreCase);) folder = folder.Parent;
        // Written by every build or changed by every commit, and tell nothing about the code. An assembly there is watched
        // like any other: it may be a library or a generator that somebody put or built there.
        files.RemoveWhere(f => IsInObj(f) && (f.EndsWith("AssemblyInfo.cs", StringComparison.OrdinalIgnoreCase) || f.EndsWith("GlobalUsings.g.cs", StringComparison.OrdinalIgnoreCase)));
        foreach (string folder in restored)
        {
            string cache = Path.Combine(folder, "project.nuget.cache");
            files.Add(Path.Combine(folder, "project.assets.json"));
            files.Add(cache);
            files.UnionWith(Packages(cache));
        }
        return files.Order(StringComparer.Ordinal).ToList();
    }

    public static IEnumerable<string> Stamps(IReadOnlyList<string> files)
    {
        var stamps = new FileStamp();
        return files.AsParallel().AsOrdered().Select(f => $"{f}={(Directory.Exists(f) ? "folder" : stamps.Of(f))}");
    }

    /// <summary>A file that was brought while the scan ran, or null.</summary>
    /// <param name="ownRestore">The loader restored packages itself before it read them.</param>
    public static string? ChangedDuring(IReadOnlyList<string> files, DateTime started, bool ownRestore)
    {
        var stamps = new FileStamp();
        var now = DateTime.UtcNow; // a time in the future says nothing
        bool Recent(DateTime time) => time >= started && time <= now;
        return files.AsParallel().FirstOrDefault(f =>
        {
            if (IsInObj(f) && (ownRestore || IsSource(f))) return false; // the load generates sources there
            if (f.EndsWith(".csproj", StringComparison.OrdinalIgnoreCase)) return false; // the fingerprint takes care of projects
            bool installed = stamps.IsInstalled(f);
            // An unpacked file keeps the time of its author, so only the time of creation tells when it came.
            return !(installed && ownRestore) && Path.Exists(f) && (Recent(File.GetCreationTimeUtc(f)) || (!installed && Recent(File.GetLastWriteTimeUtc(f))));
        });
    }

    private static bool IsInObj(string file) => file.Split('/', '\\').Contains("obj", StringComparer.OrdinalIgnoreCase);

    private static bool IsSource(string file) => file.EndsWith(".cs", StringComparison.OrdinalIgnoreCase);

    /// <summary>Installed SDKs, targeting packs, workloads and Visual Studio, by name and version.</summary>
    public static string Toolset(string solutionFolder)
    {
        var facts = new SortedSet<string>(StringComparer.Ordinal);
        foreach (System.Collections.DictionaryEntry variable in Environment.GetEnvironmentVariables())
            if (variable.Key is string name && VariablePrefixes.Any(p => name.StartsWith(p, StringComparison.OrdinalIgnoreCase))) facts.Add($"{name}={variable.Value}");
        foreach (string root in DotnetRoots(solutionFolder).Distinct(StringComparer.OrdinalIgnoreCase))
            foreach (var (folder, depth) in SdkFolders) AddNames(Path.Combine(root, folder), depth);
        if (OperatingSystem.IsWindows())
        {
            AddNames(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86), "Reference Assemblies", "Microsoft", "Framework"), 2);
            string instances = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "Microsoft", "VisualStudio", "Packages", "_Instances");
            if (Directory.Exists(instances)) facts.UnionWith(Directory.EnumerateDirectories(instances).Select(i => $"{i}={FileStamp.OfContent(Path.Combine(i, "state.json"))}"));
        }
        return string.Join('\n', facts);

        void AddNames(string folder, int depth)
        {
            if (Directory.Exists(folder))
                facts.UnionWith(Directory.EnumerateFileSystemEntries(folder, "*", new EnumerationOptions { RecurseSubdirectories = depth > 1, MaxRecursionDepth = depth - 1 }));
        }
    }

    /// <summary>MSBuild takes the SDK of the variable, of the running process, of PATH or of the folder ".dotnet" that global.json may name.</summary>
    private static IEnumerable<string> DotnetRoots(string solutionFolder)
    {
        yield return FileStamp.RunningSdk;
        if (Environment.GetEnvironmentVariable("DOTNET_ROOT") is { Length: > 0 } root) yield return root;
        yield return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".dotnet");
        string dotnet = OperatingSystem.IsWindows() ? "dotnet.exe" : "dotnet";
        foreach (string folder in (Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
            if (new FileInfo(Path.Combine(folder.Trim('"'), dotnet)) is { Exists: true } file)
                yield return Path.GetDirectoryName(file.ResolveLinkTarget(returnFinalTarget: true)?.FullName ?? file.FullName)!;
        for (var above = new DirectoryInfo(solutionFolder); above is not null; above = above.Parent) yield return Path.Combine(above.FullName, ".dotnet");
    }

    /// <summary>Restore does not touch its own files when it only brings back a deleted package.</summary>
    private static List<string> Packages(string nugetCache)
    {
        try
        {
            if (!File.Exists(nugetCache)) return [];
            using var json = JsonDocument.Parse(File.ReadAllBytes(nugetCache));
            return json.RootElement.TryGetProperty("expectedPackageFiles", out var files) ? files.EnumerateArray().Select(f => f.GetString()).OfType<string>().ToList() : [];
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException)
        {
            return []; // the file itself is watched, and restore will replace it
        }
    }

    /// <summary>MSBuild names the file it did not find: a rule set, an import, the output of another project. The text
    /// is localized, so anything that looks like a path counts. Relative ones start from the project named before them.</summary>
    private static List<string> PathsIn(string message, string solutionFolder)
    {
        string folder = solutionFolder;
        var paths = new List<string>();
        foreach (string text in FilePath().Matches(message).Select(m => m.Groups["path"].Value.Replace('\\', '/')))
        {
            string path = Path.GetFullPath(Path.Combine(folder, text));
            paths.Add(path);
            if (path.EndsWith("proj", StringComparison.OrdinalIgnoreCase)) folder = Path.GetDirectoryName(path)!;
        }
        return paths;
    }

    [GeneratedRegex("""(["'«](?<path>([A-Za-z]:)?[^"'«»*?<>|:\r\n]+\.\w+)|(?<path>([A-Za-z]:|\.\.?)?[\\/][^"'«»*?<>|:\r\n]+\.\w+))""", RegexOptions.NonBacktracking | RegexOptions.ExplicitCapture)]
    private static partial Regex FilePath();
}
