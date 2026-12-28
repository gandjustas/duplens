namespace DupLens.Core;

/// <summary>ProjectReference graph helpers shared by the loader and the incremental cache.</summary>
public static class ProjectGraph
{
    /// <summary>Projects reachable via ProjectReference from non-test-name roots. Name-based test projects
    /// outside this set cannot affect analyzed code, so --tests exclude never compiles them.</summary>
    public static HashSet<string> ReachableFromProduction(
        IEnumerable<(string Name, bool IsTestByName, IReadOnlyList<string> References)> projects)
    {
        var byName = new Dictionary<string, (bool IsTestByName, IReadOnlyList<string> References)>(StringComparer.OrdinalIgnoreCase);
        foreach (var p in projects) byName.TryAdd(p.Name, (p.IsTestByName, p.References));

        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var queue = new Queue<string>(byName.Where(p => !p.Value.IsTestByName).Select(p => p.Key));
        while (queue.Count > 0)
        {
            string name = queue.Dequeue();
            if (!seen.Add(name)) continue;
            foreach (string dep in byName[name].References)
                if (byName.ContainsKey(dep) && !seen.Contains(dep)) queue.Enqueue(dep);
        }
        return seen;
    }

    /// <summary>Maps ProjectReference includes to the names of loaded projects. Multi-target projects are
    /// loaded as "Lib(net10.0)", so a bare file name would never match them. References outside the
    /// solution, or with unexpanded MSBuild properties, fall back to the file name.</summary>
    public static IReadOnlyList<string> ResolveReferences(
        string projectPath, IEnumerable<string> includes, IReadOnlyList<(string Path, string Name)> loaded)
    {
        string dir = Path.GetDirectoryName(Path.GetFullPath(projectPath))!;
        var result = new List<string>();
        foreach (string include in includes)
        {
            string relative = include.Replace('\\', '/');
            string fileName = Path.GetFileNameWithoutExtension(relative);
            string? name = null;
            if (!relative.Contains("$(", StringComparison.Ordinal))
            {
                string full = Path.GetFullPath(Path.Combine(dir, relative));
                name = loaded.FirstOrDefault(p => string.Equals(Path.GetFullPath(p.Path), full, StringComparison.OrdinalIgnoreCase)).Name;
            }
            if (name is null)
            {
                var sameFile = loaded.Where(p => string.Equals(Path.GetFileNameWithoutExtension(p.Path), fileName, StringComparison.OrdinalIgnoreCase)).ToList();
                name = sameFile.Count == 1 ? sameFile[0].Name : fileName;
            }
            if (!result.Contains(name, StringComparer.OrdinalIgnoreCase)) result.Add(name);
        }
        return result;
    }

    /// <summary>Everything a project depends on, directly or through other projects.</summary>
    public static IReadOnlyList<string> Closure(string project, IReadOnlyDictionary<string, IReadOnlyList<string>> references)
    {
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var rest = new Stack<string>(references.GetValueOrDefault(project) ?? []);
        while (rest.Count > 0)
            if (rest.Pop() is var next && !string.Equals(next, project, StringComparison.OrdinalIgnoreCase) && seen.Add(next))
                foreach (string dependency in references.GetValueOrDefault(next) ?? []) rest.Push(dependency);
        return seen.Order(StringComparer.OrdinalIgnoreCase).ToList();
    }

    /// <summary><see cref="Closure"/> of every project.</summary>
    public static IReadOnlyDictionary<string, IReadOnlyList<string>> Closures(IReadOnlyDictionary<string, IReadOnlyList<string>> references) =>
        references.Keys.ToDictionary(p => p, p => Closure(p, references), StringComparer.OrdinalIgnoreCase);

    /// <summary>References MSBuild has evaluated, with conditions and imported files applied. In a restored solution they
    /// include the dependencies of dependencies; those stay only if the project file declares them itself, otherwise
    /// every project would look equally close and the advice where to move code would depend on the restore.</summary>
    public static IReadOnlyDictionary<string, IReadOnlyList<string>> Direct(
        IReadOnlyDictionary<string, IReadOnlyList<string>> evaluated, IReadOnlyDictionary<string, IReadOnlyList<string>> declared)
    {
        var closures = Closures(evaluated);
        return evaluated.ToDictionary(p => p.Key, p =>
        {
            var own = (declared.GetValueOrDefault(p.Key) ?? []).ToHashSet(StringComparer.OrdinalIgnoreCase);
            var indirect = p.Value.SelectMany(r => closures.GetValueOrDefault(r) ?? []).ToHashSet(StringComparer.OrdinalIgnoreCase);
            return (IReadOnlyList<string>)p.Value.Where(r => own.Contains(r) || !indirect.Contains(r)).ToList();
        }, StringComparer.OrdinalIgnoreCase);
    }
}
