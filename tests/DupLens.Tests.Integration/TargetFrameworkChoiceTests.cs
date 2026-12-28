using DupLens.Core;
using DupLens.Roslyn;

namespace DupLens.Tests.Integration;

/// <summary>A multi-target project is analyzed once, for its newest framework.</summary>
[ParallelLimiter<MsBuildLimit>]
public sealed class TargetFrameworkChoiceTests : IDisposable
{
    private readonly CorpusCopy _corpus = new();

    [Test]
    [Arguments(LoaderKind.MSBuild)]
    [Arguments(LoaderKind.Buildalyzer)]
    public async Task ModernDotNet_IsPreferredToNetFramework(LoaderKind loader)
    {
        _corpus.Edit("src/SampleCorp.Core/SampleCorp.Core.csproj", "<TargetFramework>net10.0</TargetFramework>",
            "<TargetFrameworks>net48;net10.0</TargetFrameworks><LangVersion>latest</LangVersion>");

        var outcome = await SolutionLoader.LoadAsync(new ScanOptions(_corpus.Solution, loader), CancellationToken.None);
        using var workspace = outcome.Workspace;

        var core = outcome.Projects.Single(p => p.FilePath.EndsWith("SampleCorp.Core.csproj", StringComparison.Ordinal));
        await Assert.That(core.Tfm).IsEqualTo("net10.0");
        await Assert.That(core.Compilation.SyntaxTrees.First().Options.PreprocessorSymbolNames).DoesNotContain("NETFRAMEWORK");
    }

    public void Dispose() => _corpus.Dispose();
}
