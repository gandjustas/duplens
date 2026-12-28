using System.Text.RegularExpressions;
using System.Xml;
using System.Xml.Linq;
using DupLens.Core;

namespace DupLens.Storage;

/// <summary>What the scanned solution reads, found in the text of its projects without running MSBuild: projects,
/// imported files, build files above them and sources linked from other folders. MSBuild itself would answer exactly,
/// but in 6 to 30 seconds for a large solution. So this is not an evaluator and must not grow into one: conditions
/// are ignored, which names too much, what they read from outside is noted in <see cref="Outside"/>, and whatever the
/// text does not tell goes to <see cref="Uncertain"/>, never guessed. The caller then opens the solution.</summary>
internal sealed partial class BuildInputs
{
    /// <summary>MSBuild takes them from any folder above a project.</summary>
    private static readonly string[] BuildFiles =
        ["Directory.Build.props", "Directory.Build.targets", "Directory.Packages.props", "global.json", "nuget.config", "NuGet.config", "NuGet.Config"];

    private static readonly char[] Wildcards = ['*', '?'];

    /// <summary>Properties of the SDK that decide what is compiled, whether a project mentions them or not.</summary>
    private static readonly string[] SdkProperties = ["Configuration", "Platform", "DefineConstants", "TargetFramework", "TargetFrameworks", "ImplicitUsings"];

    /// <summary>Properties that send MSBuild looking for assemblies in more folders.</summary>
    private static readonly string[] SearchPaths = ["AssemblySearchPaths", "ReferencePath", "AdditionalLibPaths"];

    /// <summary>MSBuild takes every variable as a property and ignores the case of names, on Linux too.</summary>
    private readonly Dictionary<string, string> _environment = new(StringComparer.OrdinalIgnoreCase);

    private readonly string _solutionFolder;

    private readonly Dictionary<string, XElement?> _parsed = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Texts of each file that ask about something outside it. Few have any, and common files are read for every project.</summary>
    private readonly Dictionary<string, Dictionary<XElement, List<string>>> _calls = new(StringComparer.OrdinalIgnoreCase);

    public HashSet<string> Files { get; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Folders where a new file joins the build. True when their subfolders count too.</summary>
    public Dictionary<string, bool> Folders { get; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Folders that belong to a project as a whole: every subfolder may hold its sources.</summary>
    public HashSet<string> ProjectFolders { get; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>What decides about the build besides the text of files: environment variables the projects name and
    /// files whose presence a condition checks.</summary>
    public SortedSet<string> Outside { get; } = new(StringComparer.Ordinal);

    /// <summary>Assemblies named by path. They matter when the load missed some of them.</summary>
    public HashSet<string> Assemblies { get; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>A referenced assembly whose place only MSBuild knows.</summary>
    public string? UnknownAssembly { get; private set; }

    /// <summary>An import or a pattern whose place only MSBuild knows: a change there would go unnoticed.</summary>
    public string? Uncertain { get; private set; }

    /// <param name="path">The scanned solution or project.</param>
    /// <param name="known">Projects of the last scan. The text misses references that MSBuild computes, the last scan
    /// is empty at first.</param>
    public BuildInputs(string path, IReadOnlyList<string> known)
    {
        _solutionFolder = Path.GetDirectoryName(path) + "/";
        foreach (System.Collections.DictionaryEntry variable in Environment.GetEnvironmentVariables())
            if (variable is { Key: string name, Value: string value }) _environment[name] = value;
        foreach (string name in SdkProperties) NoteVariable(name);
        var rest = new Stack<string>([path, .. known]);
        while (rest.Count > 0)
        {
            string file = rest.Pop();
            if (!File.Exists(file) || !Files.Add(file)) continue;
            string folder = Path.GetDirectoryName(file)!;
            Folders[folder] = true;
            var projects = file.EndsWith(".sln", StringComparison.OrdinalIgnoreCase) ? SlnProject().Matches(File.ReadAllText(file)).Select(m => m.Groups["path"].Value)
                : file.EndsWith(".slnx", StringComparison.OrdinalIgnoreCase) ? Parse(file)?.Descendants().Attributes("Path").Select(a => a.Value) ?? []
                : ReadProject(file, folder);
            foreach (string project in projects.Where(p => p.EndsWith(".csproj", StringComparison.OrdinalIgnoreCase))) rest.Push(FullPath(folder, project));
        }
    }

    /// <summary>Notes everything the project imports and links. Returns the projects it names.</summary>
    private List<string> ReadProject(string project, string folder)
    {
        ProjectFolders.Add(folder);
        var properties = new Dictionary<string, HashSet<string>>(StringComparer.OrdinalIgnoreCase)
        {
            ["MSBuildProjectDirectory"] = Values(folder), ["ProjectDir"] = Values(folder + "/"), ["SolutionDir"] = Values(_solutionFolder),
            ["MSBuildProjectName"] = Values(Path.GetFileNameWithoutExtension(project)),
        };
        var imports = new HashSet<(string Folder, string Path)>();
        var unresolved = new HashSet<string>(StringComparer.Ordinal);
        var items = new HashSet<(bool IsSource, string Path)>();
        var checks = new HashSet<(string Folder, string Path)>();
        var assemblies = new HashSet<string>(StringComparer.Ordinal);
        var read = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var rest = new Queue<string>([project]);
        for (var above = new DirectoryInfo(folder); above is not null; above = above.Parent)
            foreach (string name in BuildFiles.Where(name => File.Exists(Path.Combine(above.FullName, name)))) rest.Enqueue(Path.Combine(above.FullName, name));

        while (rest.Count > 0)
        {
            while (rest.TryDequeue(out string? file))
            {
                if (!read.Add(file)) continue;
                Files.Add(file);
                string here = Path.GetDirectoryName(file)!;
                foreach (var element in Parse(file)?.Descendants() ?? [])
                {
                    string Text(string value) => value.Trim().Replace("$(MSBuildThisFileDirectory)", here + "/", StringComparison.OrdinalIgnoreCase);
                    string name = element.Name.LocalName;
                    foreach (string value in _calls[file].GetValueOrDefault(element) ?? [])
                    {
                        checks.UnionWith(Existence().Matches(value).Concat(FileFunction().Matches(value)).SelectMany(m => m.Groups["path"].Value.Split(';')).Select(p => (here, Text(p))));
                        if (ExistenceCall().Count(value) != Existence().Count(value) || FileCall().Count(value) != FileFunction().Count(value) ||
                            VariableCall().Count(value) != Variable().Matches(value).Count(m => !m.Value.StartsWith('$')) || Elsewhere().IsMatch(value))
                            Uncertain ??= $"{value.Trim()} ({Path.GetFileName(file)})";
                    }
                    if (name == "HintPath") assemblies.Add(Text(element.Value));
                    if (element.Attribute("HintPath") is { } hint) assemblies.Add(Text(hint.Value));
                    if (name is "Reference" or "Analyzer" && element.Attribute("Include") is { } assembly)
                        assemblies.UnionWith(assembly.Value.Split(';').Select(Text).Where(a => a.EndsWith(".dll", StringComparison.OrdinalIgnoreCase)));
                    if (element.Parent?.Name.LocalName == "PropertyGroup")
                    {
                        string value = Text(element.Value);
                        (properties.TryGetValue(name, out var values) ? values : properties[name] = Values()).Add(value);
                        // The SDK imports files named by properties, such as CustomAfterMicrosoftCommonTargets. A list of patterns excludes files.
                        if (value.IndexOfAny(['*', ';']) < 0 && (value.EndsWith(".props", StringComparison.OrdinalIgnoreCase) || value.EndsWith(".targets", StringComparison.OrdinalIgnoreCase)))
                            imports.Add((here, value));
                    }
                    else if (name == "Import" && element.Attribute("Project") is { } import)
                        imports.Add((here, Text(import.Value)));
                    else if (element.Attribute("Include") is { } include)
                        items.UnionWith(include.Value.Split(';').Select(part => (name == "Compile", Text(part))));
                }
            }
            // A property may be set in a file imported later, so unresolved imports are tried again after every round.
            unresolved.Clear();
            foreach (var (importer, text) in imports)
            {
                var paths = Expand(text, properties);
                if (paths is null) unresolved.Add(text);
                foreach (string path in paths ?? [])
                    foreach (string file in path.IndexOfAny(Wildcards) < 0 ? [FullPath(importer, path)] : Watch(importer, path))
                        if (!read.Contains(file) && File.Exists(file)) rest.Enqueue(file);
            }
        }
        foreach (var (importer, text) in checks)
        {
            var paths = Expand(text, properties);
            if (paths is null) unresolved.Add(text);
            // Relative to the file or to the project, depending on the element.
            foreach (string path in (paths ?? []).Where(p => p.Length > 0).SelectMany(p => new[] { FullPath(importer, p), FullPath(folder, p) }))
            {
                Outside.Add($"exists {path}={Path.Exists(path)}");
                if (File.Exists(path)) Files.Add(path); // a function may read it
            }
        }
        foreach (string text in assemblies)
        {
            var paths = Expand(text, properties);
            if (paths is null || paths.Exists(p => p.IndexOfAny(Wildcards) >= 0)) UnknownAssembly ??= $"{text} ({Path.GetFileName(project)})";
            else Assemblies.UnionWith(paths.Select(p => FullPath(folder, p)));
        }
        if (SearchPaths.FirstOrDefault(properties.ContainsKey) is { } search) UnknownAssembly ??= $"$({search}) ({Path.GetFileName(project)})";
        if (unresolved.Count > 0) Uncertain ??= $"{unresolved.First()} ({Path.GetFileName(project)})";

        var projects = new List<string>();
        foreach (var (isSource, text) in items)
        {
            var paths = Expand(text, properties)?.SelectMany(p => p.Split(';', StringSplitOptions.TrimEntries)).ToList();
            foreach (string path in paths ?? [text])
            {
                bool isProject = path.EndsWith(".csproj", StringComparison.OrdinalIgnoreCase), isCode = path.EndsWith(".cs", StringComparison.OrdinalIgnoreCase);
                bool isPattern = path.IndexOfAny(Wildcards) >= 0;
                if (paths is null)
                {
                    // A single file is known after the first scan.
                    if ((isPattern && (isSource || isCode || isProject)) || (isSource && !isCode)) Uncertain ??= $"{path} ({Path.GetFileName(project)})";
                }
                else if (isPattern)
                {
                    // Items of any name may be compiled later as @(Name).
                    if (isSource || isCode || isProject || path[^1] == '*') Watch(folder, path);
                }
                else if (!isCode && !isProject || path.Contains('(', StringComparison.Ordinal)) continue;
                else if (isProject) projects.Add(path);
                else if (FullPath(folder, path) is var source && File.Exists(source)) Files.Add(source);
            }
        }
        return projects;
    }

    private static HashSet<string> Values(params string[] values) => new(values, StringComparer.Ordinal);

    /// <summary>Notes the folder of a pattern and returns the files that match it now.</summary>
    private IEnumerable<string> Watch(string from, string pattern)
    {
        pattern = pattern.Replace('\\', '/');
        int name = pattern.LastIndexOf('/', pattern.IndexOfAny(Wildcards)) + 1;
        string folder = Path.TrimEndingDirectorySeparator(FullPath(from, pattern[..name]));
        if (Path.GetPathRoot(folder) == folder) Uncertain ??= pattern; // most likely an empty property, not the whole disk
        else if (Directory.Exists(folder))
        {
            bool deep = pattern[name..].Contains('/', StringComparison.Ordinal) || pattern[name..].StartsWith("**", StringComparison.Ordinal);
            Folders[folder] = Folders.GetValueOrDefault(folder) || deep;
            return Directory.EnumerateFiles(folder, "*", deep ? SearchOption.AllDirectories : SearchOption.TopDirectoryOnly)
                .Where(f => Glob.IsMatch(Path.GetRelativePath(folder, f), pattern[name..]));
        }
        return [];
    }

    /// <summary>All values the text may have, or null when a property is set elsewhere or by a function. None for files
    /// that need no watching.</summary>
    private List<string>? Expand(string text, Dictionary<string, HashSet<string>> properties, int depth = 0)
    {
        if (Constant().IsMatch(text)) return [];
        var match = Property().Match(text);
        if (!match.Success) return text.Contains("$(", StringComparison.Ordinal) ? null : [text];
        string name = match.Groups["name"].Value;
        IEnumerable<string> values = properties.GetValueOrDefault(name) ?? Values();
        if (_environment.TryGetValue(name, out string? variable)) values = values.Append(variable);
        if (depth == 10 || !values.Any()) return null;
        var result = new List<string>();
        foreach (string value in values)
        {
            if (Expand(text[..match.Index] + value + text[(match.Index + match.Length)..], properties, depth + 1) is not { } variants) return null;
            result.AddRange(variants);
            if (result.Count > 50) return null;
        }
        return result;
    }

    private static string FullPath(string folder, string path) => Path.GetFullPath(Path.Combine(folder, path.Replace('\\', '/')));

    private XElement? Parse(string file)
    {
        if (_parsed.TryGetValue(file, out var root)) return root;
        try
        {
            root = XDocument.Load(file).Root;
        }
        catch (XmlException)
        {
            root = null; // global.json, or a broken project the loader will report
        }
        foreach (string name in (root?.DescendantsAndSelf() ?? []).SelectMany(TextsOf).SelectMany(t => Variable().Matches(t)).Select(m => m.Groups["name"].Value)) NoteVariable(name);
        _calls[file] = (root?.DescendantsAndSelf() ?? []).Select(e => (Element: e, Texts: TextsOf(e).Where(t => OutsideCall().IsMatch(t)).ToList()))
            .Where(e => e.Texts.Count > 0 && !IsInTarget(e.Element)).ToDictionary(e => e.Element, e => e.Texts);
        return _parsed[file] = root;
    }

    /// <summary>Targets run when the sources are known.</summary>
    private static bool IsInTarget(XElement element) => element.AncestorsAndSelf().Any(e => e.Name.LocalName is "Target" or "UsingTask");

    /// <summary>Where a property or a function may be: both need a parenthesis.</summary>
    private static IEnumerable<string> TextsOf(XElement element) => element.Attributes().Select(a => a.Value).Concat(element.Nodes().OfType<XText>().Select(t => t.Value))
        .Where(t => t.Contains('(', StringComparison.Ordinal));

    private void NoteVariable(string name)
    {
        if (_environment.TryGetValue(name, out string? value)) Outside.Add($"env {name.ToUpperInvariant()}={value}");
    }

    /// <summary>The old .sln format is not XML; its paths are always in double quotes.</summary>
    [GeneratedRegex(@"""(?<path>[^""]+\.csproj)""", RegexOptions.NonBacktracking | RegexOptions.IgnoreCase | RegexOptions.ExplicitCapture)]
    private static partial Regex SlnProject();

    /// <summary>Files of the installed SDK and of packages, whose content never changes, and build files above the project, which are all read.</summary>
    [GeneratedRegex(@"^\$\((MSBuild(Extensions|Tools|Bin|SDKs|FrameworkTools)Path(32|64)?|VSToolsPath|NetCoreRoot|NuGetPackageRoot)\)|^\$\(\[MSBuild\]::GetPathOfFileAbove\(\s*['""]?Directory\.(Build|Packages)\.(props|targets)\b",
        RegexOptions.NonBacktracking | RegexOptions.IgnoreCase | RegexOptions.ExplicitCapture)]
    private static partial Regex Constant();

    /// <summary>Any mention counts: a condition, a value or a function such as $(Name.ToLower()).</summary>
    [GeneratedRegex(@"\$\((?<name>[\w-]+)|GetEnvironmentVariable\s*\(\s*(['""`](?<name>[^'""`$%]+)['""`]|(?<name>[\w-]+))\s*\)", RegexOptions.NonBacktracking | RegexOptions.IgnoreCase | RegexOptions.ExplicitCapture)]
    private static partial Regex Variable();

    [GeneratedRegex(@"\b(Exists|GetEnvironmentVariable)\s*\(|\bIO\.File\]::|\bIO\.Directory\]::(Get|Enumerate)|\bRegistry:|\bGetRegistryValue|\bExpandEnvironmentVariables|\bGetEnvironmentVariables", RegexOptions.NonBacktracking | RegexOptions.IgnoreCase | RegexOptions.ExplicitCapture)]
    private static partial Regex OutsideCall();

    /// <summary>Each construct below has two patterns: any call and a call that the text explains. A call that only the
    /// first one finds is beyond this class.</summary>
    [GeneratedRegex(@"\bGetEnvironmentVariable\s*\(", RegexOptions.NonBacktracking | RegexOptions.IgnoreCase | RegexOptions.ExplicitCapture)]
    private static partial Regex VariableCall();

    [GeneratedRegex(@"\bExists\s*\(", RegexOptions.NonBacktracking | RegexOptions.IgnoreCase | RegexOptions.ExplicitCapture)]
    private static partial Regex ExistenceCall();

    /// <summary>Quotes are optional around a name without spaces.</summary>
    [GeneratedRegex(@"\bExists\s*\(\s*(['""`](?<path>[^'""`]*)['""`]|(?<path>([^'""`()\s$@%]|\$\([\w.-]+\))+)\s*\))", RegexOptions.NonBacktracking | RegexOptions.IgnoreCase | RegexOptions.ExplicitCapture)]
    private static partial Regex Existence();

    [GeneratedRegex(@"\bIO\.File\]::", RegexOptions.NonBacktracking | RegexOptions.IgnoreCase | RegexOptions.ExplicitCapture)]
    private static partial Regex FileCall();

    [GeneratedRegex(@"\bIO\.File\]::\w+\s*\(\s*(['""`](?<path>[^'""`]*)['""`]|(?<path>([^'""`(),\s$@%]|\$\([\w.-]+\))+)\s*[,)])", RegexOptions.NonBacktracking | RegexOptions.IgnoreCase | RegexOptions.ExplicitCapture)]
    private static partial Regex FileFunction();

    /// <summary>Lists of files, the registry and all variables at once.</summary>
    [GeneratedRegex(@"\bIO\.Directory\]::(Get|Enumerate)|\bRegistry:|\bGetRegistryValue|\bExpandEnvironmentVariables|\bGetEnvironmentVariables", RegexOptions.NonBacktracking | RegexOptions.IgnoreCase | RegexOptions.ExplicitCapture)]
    private static partial Regex Elsewhere();

    [GeneratedRegex(@"\$\((?<name>[\w.-]+)\)", RegexOptions.NonBacktracking | RegexOptions.ExplicitCapture)]
    private static partial Regex Property();
}
