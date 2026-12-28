using System.Diagnostics;
using System.Text.RegularExpressions;
using System.Xml.Linq;

namespace DupLens.History;

/// <summary>Package versions of a repository, taken from one recent commit for all of its trees.</summary>
internal static partial class Packages
{
    /// <summary>The newest commit of each repository in the corpus.</summary>
    public static readonly IReadOnlyDictionary<string, string> From = new Dictionary<string, string>(StringComparer.Ordinal)
    {
        ["OrchardCore"] = "709b24778f", ["jellyfin"] = "ffe846719e", ["MassTransit"] = "42e28676e3",
        ["bitwarden"] = "5b1d1c0b52", ["NuGet.Client"] = "b9583fa8e2", ["duplicati"] = "dfac2637c8",
        ["Radarr"] = "165227518482", ["Umbraco-CMS"] = "0955e6aeb211", ["akka.net"] = "c00bbcb8002f",
        ["btcpayserver"] = "4a36fe4b5973", ["nopCommerce"] = "3df67943621a",
    };

    /// <summary>The framework the packages of that commit are made for.</summary>
    public static string Framework(string name) => name is "jellyfin" or "Umbraco-CMS" or "nopCommerce" ? "net11.0" : "net10.0";

    /// <summary>All projects share one list, so two versions of a test framework would make its names ambiguous: the rare one goes.</summary>
    private static readonly IReadOnlyDictionary<string, string[]> Without = new Dictionary<string, string[]>(StringComparer.Ordinal)
    {
        ["bitwarden"] = ["xunit.v3", "Neovolve.Logging.Xunit"], ["duplicati"] = ["MSTest.TestFramework", "MSTest.TestAdapter"],
        // The repository's own published packages repeat its sources, and .NET 10 has the methods of System.Linq.Async itself.
        ["akka.net"] = ["Akka", "Akka.Cluster", "Akka.Cluster.Sharding", "Akka.Cluster.Tools", "Akka.DistributedData", "Akka.DistributedData.LightningDB", "Akka.Management",
            "Akka.Persistence.Sql", "Akka.Bootstrap.Docker", "Aaron.Akka.Reminders", "Aaron.Akka.Reminders.Sqlite", "System.Linq.Async",
            "xunit", "xunit.runner.utility", "FsCheck.Xunit", "Verify.Xunit"],
        ["Umbraco-CMS"] = ["System.Linq.Async"],
    };

    private const string TestPackages = "tests/Directory.Packages.props";

    /// <summary>Packages that the labelled commits use and the newest one does not.</summary>
    private static readonly IReadOnlyDictionary<string, (string Name, string Version)[]> Removed = new Dictionary<string, (string, string)[]>(StringComparer.Ordinal)
    {
        ["MassTransit"] = [("GreenPipes", "4.0.1"), ("Automatonymous", "5.1.3"), ("Castle.Windsor", "6.0.0")],
    };

    /// <summary>Versions that nuget.org can restore together. Packages from private feeds or for other platforms are left out.</summary>
    public static async Task<List<(string Name, string Version)>> LoadAsync(Repository repo, string name, string root, CancellationToken ct)
    {
        string dir = Path.Combine(root, "packages-" + name), list = Path.Combine(dir, From[name] + ".txt");
        if (File.Exists(list)) return [.. (await File.ReadAllLinesAsync(list, ct)).Select(l => l.Split(' ')).Select(p => (p[0], p[1]))];
        Directory.CreateDirectory(dir);
        var packages = Read(repo, From[name]);
        packages.RemoveAll(p => Without.GetValueOrDefault(name, []).Contains(p.Name, StringComparer.OrdinalIgnoreCase));
        packages.AddRange(Removed.GetValueOrDefault(name, []).Where(p => !packages.Exists(x => x.Name.Equals(p.Name, StringComparison.OrdinalIgnoreCase))));
        for (string output = "", project = Path.Combine(dir, "Packages.csproj"); ;)
        {
            await WriteProjectAsync(project, Framework(name), packages, ct);
            if ((output = await RestoreAsync(project, ct)).Length == 0) break;
            // All projects of the repository share one list, so two of them may need different versions of a dependency.
            var pins = Conflict().Matches(output).Select(m => (Name: m.Groups["name"].Value, Version: m.Groups["version"].Value)).Distinct()
                .Where(p => !packages.Contains(p)).ToList();
            packages.RemoveAll(p => pins.Exists(x => x.Name.Equals(p.Name, StringComparison.OrdinalIgnoreCase)));
            packages.AddRange(pins);
            var left = Rejected().Matches(output).Select(m => (Name: m.Groups["name"].Value, Code: m.Groups["code"].Value)).Distinct().ToList();
            int removed = packages.RemoveAll(p => left.Exists(x => x.Name.Equals(p.Name, StringComparison.OrdinalIgnoreCase)));
            if (pins.Count + removed == 0) throw new InvalidOperationException(output);
            foreach (var (package, version) in pins) Console.WriteLine($"{name}: конфликт версий, взята {package} {version}");
            foreach (var (package, code) in left) Console.WriteLine($"{name}: не восстановлен {package} ({code})");
        }
        await File.WriteAllLinesAsync(list, packages.Select(p => p.Name + " " + p.Version), ct);
        return packages;
    }

    public static async Task WriteProjectAsync(string project, string framework, IEnumerable<(string Name, string Version)> packages, CancellationToken ct)
    {
        string dir = Path.GetDirectoryName(project)!;
        await File.WriteAllTextAsync(Path.Combine(dir, "Directory.Build.props"), "<Project />", ct);
        await File.WriteAllTextAsync(Path.Combine(dir, "Directory.Packages.props"), "<Project />", ct);
        await File.WriteAllTextAsync(project, new XElement("Project", new XAttribute("Sdk", "Microsoft.NET.Sdk"),
            new XElement("PropertyGroup", new XElement("TargetFramework", framework), new XElement("ImplicitUsings", "enable"),
                new XElement("LangVersion", "latest"), new XElement("NuGetAudit", "false"), new XElement("NoWarn", "$(NoWarn);NU1605;NU1608;NU1701")),
            new XElement("ItemGroup", new XElement("FrameworkReference", new XAttribute("Include", "Microsoft.AspNetCore.App")),
                packages.Select(p => new XElement("PackageReference", new XAttribute("Include", p.Name), new XAttribute("Version", p.Version),
                    new XAttribute("ExcludeAssets", "build;buildTransitive;analyzers;contentFiles"))))).ToString(), ct);
    }

    /// <summary>Empty when the restore succeeded, otherwise its output.</summary>
    public static async Task<string> RestoreAsync(string project, CancellationToken ct)
    {
        var start = new ProcessStartInfo("dotnet", $"restore \"{project}\" -v q") { UseShellExecute = false, RedirectStandardOutput = true };
        start.Environment["DOTNET_CLI_UI_LANGUAGE"] = "en";
        using var restore = Process.Start(start)!;
        string output = await restore.StandardOutput.ReadToEndAsync(ct);
        await restore.WaitForExitAsync(ct);
        return restore.ExitCode == 0 ? "" : output + " "; // never empty on a failure
    }

    private static List<(string Name, string Version)> Read(Repository repo, string commit)
    {
        var files = repo.Files(commit, p => p.EndsWith(".csproj", StringComparison.OrdinalIgnoreCase)
            || !p.Contains('/') && p.StartsWith("Directory.", StringComparison.Ordinal) && p.EndsWith(".props", StringComparison.Ordinal)
            || p == TestPackages);
        var documents = files.ToDictionary(f => f.Path, f => XDocument.Parse(repo.Blob(f.Blob)), StringComparer.Ordinal);
        var properties = documents.Where(d => d.Key.EndsWith(".props", StringComparison.Ordinal)).SelectMany(d => d.Value.Descendants())
            .Where(e => e.Parent?.Name.LocalName == "PropertyGroup").GroupBy(e => e.Name.LocalName, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => g.Last().Value, StringComparer.OrdinalIgnoreCase);
        string Expand(string version)
        {
            for (int depth = 0; depth < 5 && version.Contains("$("); depth++)
                version = Property().Replace(version, m => properties.GetValueOrDefault(m.Groups["name"].Value, ""));
            return version.Split(',')[0].Trim('[', ']', '(', ')', ' '); // the lower bound of a range
        }

        bool central = documents.TryGetValue("Directory.Packages.props", out var props);
        // Tests may add their own packages to the common ones.
        var items = central ? props!.Descendants().Concat(documents.GetValueOrDefault(TestPackages)?.Descendants() ?? []).Where(e => e.Name.LocalName == "PackageVersion")
            : documents.Values.SelectMany(d => d.Descendants()).Where(e => e.Name.LocalName == "PackageReference");
        return [.. items.Select(e => (Name: (string?)e.Attribute("Include"), Version: Expand((string?)e.Attribute("Version") ?? (string?)e.Attribute("version")
                ?? e.Elements().FirstOrDefault(c => c.Name.LocalName == "Version")?.Value ?? "")))
            .Where(p => p.Name is { Length: > 0 } && p.Version.Length > 0 && !p.Version.Contains('$'))
            .GroupBy(p => p.Name!, StringComparer.OrdinalIgnoreCase)
            // Projects without central versions may disagree: the newest version wins.
            .Select(g => (g.Key, central ? g.First().Version : g.Select(p => p.Version).MaxBy(v => Version.TryParse(v.Split('-')[0], out var n) ? n : new Version())!))];
    }

    [GeneratedRegex(@"\$\((?<name>\w+)\)", RegexOptions.ExplicitCapture, 1000)]
    private static partial Regex Property();

    [GeneratedRegex(@"error (?<code>NU\d+): .*?[Pp]ackage '?(?<name>[\w.\-]+\w)", RegexOptions.ExplicitCapture, 1000)]
    private static partial Regex Rejected();

    [GeneratedRegex(@"error NU1107: .*?Install/reference (?<name>\S+) (?<version>\S+) directly", RegexOptions.ExplicitCapture, 1000)]
    private static partial Regex Conflict();
}
