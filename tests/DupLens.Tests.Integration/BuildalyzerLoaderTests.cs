using System.Diagnostics;
using DupLens.Core;

namespace DupLens.Tests.Integration;

/// <summary>Buildalyzer is the automatic fallback, so it must find the same duplicates as MSBuildWorkspace
/// and leave the scanned solution intact.</summary>
[ParallelLimiter<MsBuildLimit>]
public sealed class BuildalyzerLoaderTests : IDisposable
{
    private const string App = "src/SampleCorp.App/SampleCorp.App.csproj";
    private const string Core = "src/SampleCorp.Core/SampleCorp.Core.csproj";
    private const string OneTarget = "<TargetFramework>net10.0</TargetFramework>";
    private const string TwoTargets = "<TargetFrameworks>netstandard2.1;net10.0</TargetFrameworks><LangVersion>latest</LangVersion>";
    private readonly CorpusCopy _corpus = new();

    private async Task AssertMatchesMsBuildAsync(ScanOptions? options = null)
    {
        options ??= new ScanOptions(_corpus.Solution);
        var actual = await _corpus.ScanCoreAsync(options with { Loader = LoaderKind.Buildalyzer }, cached: false);
        await RunDotnetAsync("restore");
        var expected = await _corpus.ScanCoreAsync(options with { Loader = LoaderKind.MSBuild }, cached: false);
        await Assert.That(actual.LoaderUsed).IsEqualTo("buildalyzer");
        await Assert.That(actual.LoadIssues ?? []).IsEmpty();
        await Assert.That(Describe(actual)).IsEqualTo(Describe(expected));
        await Assert.That(actual.Families).IsNotEmpty();
    }

    // Names are left out: MSBuildWorkspace adds the framework to the names of multi-target projects.
    private static string Describe(ScanResult r) => string.Join('\n',
        r.Families.Select(f => $"{f.Kind} {f.FamilyFingerprint.ToHex()} {f.Members.Count} {f.Review}").Order(StringComparer.Ordinal)
            .Prepend($"units {r.UnitsAnalyzed}, files {r.FilesAnalyzed}, projects {r.ProjectsAnalyzed}"));

    [Test]
    public async Task BuiltSolution_MatchesMsBuild_AndKeepsBuildOutput()
    {
        await RunDotnetAsync("build");
        var before = BuildOutput();
        await Assert.That(before).IsNotEmpty();

        var result = await _corpus.ScanCoreAsync(new ScanOptions(_corpus.Solution, LoaderKind.Buildalyzer), cached: false);

        await Assert.That(result.LoadIssues ?? []).IsEmpty();
        await Assert.That(BuildOutput().SequenceEqual(before)).IsTrue();
        await AssertMatchesMsBuildAsync();
    }

    [Test]
    public async Task NeverBuiltSolution_BindsProjectReferencesFromSource() => await AssertMatchesMsBuildAsync();

    [Test]
    public async Task ReferencedProjectOutsideSolution_IsLoaded()
    {
        _corpus.Edit("SampleCorp.slnx", "<Project Path=\"src/SampleCorp.Core/SampleCorp.Core.csproj\" />", "");
        await AssertMatchesMsBuildAsync();
        await AssertMatchesMsBuildAsync(new ScanOptions(_corpus.File(App)));
    }

    [Test]
    public async Task MultiTargetReference_IsLoaded()
    {
        _corpus.Edit(Core, OneTarget, TwoTargets);
        _corpus.Edit("src/SampleCorp.Core/Orders.cs", "public sealed record OrderLine",
            "#if NETSTANDARD\npublic static class OnlyOldTarget;\n#endif\npublic sealed record OrderLine");
        await File.WriteAllTextAsync(_corpus.File("src/SampleCorp.Core/IsExternalInit.cs"),
            "#if NETSTANDARD\nnamespace System.Runtime.CompilerServices { internal static class IsExternalInit; }\n#endif");
        _corpus.AddProject("SampleCorp.Old", "using SampleCorp.Core;\nnamespace SampleCorp.Old;\npublic class Uses { public static System.Type Old = typeof(OnlyOldTarget); }");
        _corpus.Edit("src/SampleCorp.Old/SampleCorp.Old.csproj", TwoTargets, "<TargetFramework>netstandard2.1</TargetFramework><LangVersion>latest</LangVersion>");
        _corpus.Edit("src/SampleCorp.Old/SampleCorp.Old.csproj", "</Project>",
            "<ItemGroup><ProjectReference Include=\"../SampleCorp.Core/SampleCorp.Core.csproj\" /></ItemGroup></Project>");

        var outcome = await Roslyn.SolutionLoader.LoadAsync(new ScanOptions(_corpus.Solution, LoaderKind.Buildalyzer), CancellationToken.None);

        await Assert.That(outcome.LoadIssues).IsEmpty();
        await Assert.That(outcome.Projects.Single(p => p.Name == "SampleCorp.Core").Tfm).IsEqualTo("net10.0");
        // Old sees a type that only the netstandard2.1 build of Core declares.
        var errors = outcome.Projects.Single(p => p.Name == "SampleCorp.Old").Compilation.GetDiagnostics()
            .Where(d => d.Severity == Microsoft.CodeAnalysis.DiagnosticSeverity.Error);
        await Assert.That(errors).IsEmpty();
        await AssertMatchesMsBuildAsync();
    }

    [Test]
    public async Task TestsExclude_SkipsTestProject()
    {
        _corpus.AddProject("SampleCorp.Tests", "namespace SampleCorp.Tests; public class Empty;");
        await AssertMatchesMsBuildAsync(new ScanOptions(_corpus.Solution, Tests: TestsMode.Exclude));
    }

    private List<string> BuildOutput() => Directory.EnumerateFiles(_corpus.File("src"), "*", SearchOption.AllDirectories)
        .Where(f => f.EndsWith(".dll", StringComparison.Ordinal) || f.EndsWith(".pdb", StringComparison.Ordinal) || f.Contains($"{Path.DirectorySeparatorChar}bin{Path.DirectorySeparatorChar}", StringComparison.Ordinal))
        .Order(StringComparer.Ordinal)
        .Select(f => $"{f} {Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(File.ReadAllBytes(f)))}").ToList();

    private async Task RunDotnetAsync(string command)
    {
        using var process = Process.Start(new ProcessStartInfo("dotnet", [command, _corpus.Solution, "-nologo", "-v", "q", "-nodeReuse:false"])
        {
            RedirectStandardOutput = true, UseShellExecute = false, WorkingDirectory = _corpus.File("."),
        })!;
        string output = await process.StandardOutput.ReadToEndAsync();
        await process.WaitForExitAsync();
        await Assert.That(process.ExitCode).IsEqualTo(0).Because(output);
    }

    public void Dispose() => _corpus.Dispose();
}
