using System.Xml.Linq;
using DupLens.Core;
using DupLens.Roslyn;

namespace DupLens.History;

/// <summary>Reads methods from any commit without building the old solution: all sources of the tree form one
/// project with current packages, then projects and references are restored from the .csproj files of that commit.</summary>
internal static class Workspace
{
    public static bool IsSource(string path) => path.EndsWith(".cs", StringComparison.OrdinalIgnoreCase)
        && !path.Contains("/obj/", StringComparison.OrdinalIgnoreCase) && !path.Contains("/Templates/", StringComparison.OrdinalIgnoreCase)
        && !path.Contains("/templates/", StringComparison.Ordinal) && !path.EndsWith(".Designer.cs", StringComparison.OrdinalIgnoreCase);

    /// <summary>Sources that belong to some project of the commit.</summary>
    public static HashSet<string> ProjectFiles(Repository repo, string commit)
    {
        var tree = repo.Files(commit, p => IsSource(p) || p.EndsWith(".csproj", StringComparison.OrdinalIgnoreCase));
        var homes = tree.Where(f => !IsSource(f.Path)).Select(f => Folder(f.Path)).Where(d => d.Length > 0).ToHashSet(StringComparer.OrdinalIgnoreCase);
        bool Owned(string file)
        {
            for (string folder = Folder(file); folder.Length > 0; folder = Folder(folder))
                if (homes.Contains(folder)) return true;
            return false;
        }
        return tree.Select(f => f.Path).Where(p => IsSource(p) && Owned(p)).ToHashSet(StringComparer.Ordinal);
    }

    public static async Task<UnitBatch> LoadAsync(Repository repo, string commit, string name,
        IReadOnlyList<(string Name, string Version)> packages, IReadOnlySet<string> files, string root, CancellationToken ct)
    {
        string dir = Path.Combine(root, commit[..10]);
        var tree = repo.Files(commit, p => IsSource(p) || p.EndsWith(".csproj", StringComparison.OrdinalIgnoreCase)
            || p.EndsWith("/project.json", StringComparison.OrdinalIgnoreCase));
        string project = Path.Combine(dir, "History.Tree.csproj"), marker = Path.Combine(dir, "ready.txt");
        string content = string.Join('\n', [Packages.Framework(name), .. packages.Select(p => p.Name + " " + p.Version), .. files.Order(StringComparer.Ordinal)]);
        if (!File.Exists(marker) || await File.ReadAllTextAsync(marker, ct) != content)
        {
            await PrepareAsync(repo, name, tree, packages, files, dir, project, ct);
            await File.WriteAllTextAsync(marker, content, ct);
        }

        using var source = new RoslynUnitSource();
        var batch = await source.ExtractAsync(new ScanOptions(project, Tests: TestsMode.Include, Semantic: true, Excludes: ["rest/**"]), ct);
        return Restore(repo, tree, batch, Path.Combine(dir, "read"));
    }

    private static async Task PrepareAsync(Repository repo, string name, List<(string Path, string Blob)> tree, IReadOnlyList<(string Name, string Version)> packages,
        IReadOnlySet<string> files, string dir, string project, CancellationToken ct)
    {
        Directory.CreateDirectory(dir);
        foreach (string old in new[] { "read", "rest" }.Select(d => Path.Combine(dir, d)).Where(Directory.Exists)) Directory.Delete(old, recursive: true);
        // Only the files of the pairs are analysed, the others provide types.
        foreach (var (path, blob) in tree.Where(f => IsSource(f.Path)))
        {
            string target = Path.Combine(dir, files.Contains(path) ? "read" : "rest", path);
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            await File.WriteAllTextAsync(target, repo.Blob(blob), ct);
        }
        await Packages.WriteProjectAsync(project, Packages.Framework(name), packages, ct);
        if (await Packages.RestoreAsync(project, ct) is { Length: > 0 } output) throw new InvalidOperationException(output);
    }

    private static UnitBatch Restore(Repository repo, List<(string Path, string Blob)> tree, UnitBatch batch, string root)
    {
        // Early commits describe projects in project.json. Their references are not read.
        var projects = tree.Where(f => !IsSource(f.Path)).GroupBy(f => Folder(f.Path), StringComparer.OrdinalIgnoreCase)
            // Templates for tests may keep two projects in one folder.
            .ToDictionary(g => g.Key, g => g.First(), StringComparer.OrdinalIgnoreCase);
        string Name(string project) => project.EndsWith(".json", StringComparison.OrdinalIgnoreCase)
            ? Folder(project).Split('/')[^1] : Path.GetFileNameWithoutExtension(project);
        string Owner(string file)
        {
            for (string folder = Folder(file); folder.Length > 0; folder = Folder(folder))
                if (projects.TryGetValue(folder, out var project)) return project.Path;
            throw new InvalidDataException("Файл вне проекта: " + file);
        }

        var references = projects.Values.DistinctBy(p => Name(p.Path)).ToDictionary(p => Name(p.Path), p => (IReadOnlyList<string>)(
            p.Path.EndsWith(".json", StringComparison.OrdinalIgnoreCase) ? [] : [.. Xml(repo.Blob(p.Blob)).Descendants()
                .Where(e => e.Name.LocalName == "ProjectReference").Select(e => (string?)e.Attribute("Include")).OfType<string>()
                .Select(r => Path.GetFileNameWithoutExtension(r.Replace('\\', '/')))]), StringComparer.Ordinal);
        var units = batch.Units.Select(u =>
        {
            string file = Path.GetRelativePath(root, u.Info.FilePath).Replace('\\', '/');
            return u with { Info = u.Info with { FilePath = file, ProjectName = Name(Owner(file)), IsTest = IsTest(file) } };
        }).ToList();
        return batch with { Units = units, ProjectReferences = references, LinkedSources = null };
    }

    // Old trees keep a few project files with nothing in them.
    private static XDocument Xml(string text) => string.IsNullOrWhiteSpace(text.Trim('\uFEFF')) ? new XDocument() : XDocument.Parse(text);

    private static bool IsTest(string file) => file.Split('/')[..^1].Any(f => f.Equals("test", StringComparison.OrdinalIgnoreCase)
        || f.Equals("tests", StringComparison.OrdinalIgnoreCase) || f.EndsWith("UnitTest", StringComparison.Ordinal)
        || (f + ".").Contains(".Test.", StringComparison.Ordinal) || (f + ".").Contains(".Tests.", StringComparison.Ordinal));

    private static string Folder(string path) => path.LastIndexOf('/') is var i and > 0 ? path[..i] : "";
}
