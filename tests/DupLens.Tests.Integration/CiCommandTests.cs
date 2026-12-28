using System.Diagnostics;
using DupLens.Cli;

namespace DupLens.Tests.Integration;

/// <summary>"duplens ci" as a project uses it: with and without a baseline, and from the pre-commit hook.</summary>
[ParallelLimiter<MsBuildLimit>]
public sealed class CiCommandTests : IDisposable
{
    private readonly CorpusCopy _corpus = new();

    private string Root => Path.GetDirectoryName(_corpus.Solution)!;
    private string Baseline => _corpus.File("duplens.baseline.json");

    private static Task<int> CiAsync(params string[] args) => CliApp.RunAsync(["ci", .. args]);

    private void AddCopy(string name) => _corpus.Write($"src/SampleCorp.Core/{name}.cs",
        File.ReadAllText(_corpus.File("src/SampleCorp.Core/Invoicing.cs")).Replace("InvoiceService", name, StringComparison.Ordinal));

    [Test]
    public async Task WithoutBaseline_EveryExactCopyFails()
    {
        await Assert.That(await CiAsync(_corpus.Solution)).IsEqualTo(CliApp.Findings);
        string report = _corpus.File(".duplens/report");
        await Assert.That(await File.ReadAllTextAsync(Path.Combine(report, "duplens-report.sarif"))).Contains("\"level\": \"error\"");
        await Assert.That(await File.ReadAllTextAsync(_corpus.File(".duplens/.gitignore"))).IsEqualTo("*\n");
        await Assert.That(await CiAsync(_corpus.Solution, "--fail-on", "none")).IsEqualTo(CliApp.Clean);
        _corpus.Write("duplens.json", """{ "ci": { "minTokens": 500 } }""");
        await Assert.That(await CiAsync(_corpus.Solution)).IsEqualTo(CliApp.Clean); // nothing is that long
    }

    [Test]
    public async Task Baseline_AcceptsKnownCopies_AndOnlyThem()
    {
        await Assert.That(await CiAsync("baseline", _corpus.Solution)).IsEqualTo(CliApp.Clean);
        string saved = await File.ReadAllTextAsync(Baseline);
        await Assert.That(await CiAsync(_corpus.Solution)).IsEqualTo(CliApp.Clean);
        await Assert.That(await CiAsync(_corpus.Solution, "--fail-on", "new")).IsEqualTo(CliApp.Clean);

        // Moved lines and a new name are the same copies.
        _corpus.Edit("src/SampleCorp.Core/Invoicing.cs", "namespace", "// a comment\n\nnamespace");
        await Assert.That(await CiAsync("baseline", _corpus.Solution)).IsEqualTo(CliApp.Clean);
        await Assert.That(await File.ReadAllTextAsync(Baseline)).IsEqualTo(saved);
        _corpus.Edit("src/SampleCorp.Core/Invoicing.cs", "ComputeAmount", "ComputeInvoiceAmount");
        await Assert.That(await CiAsync(_corpus.Solution)).IsEqualTo(CliApp.Clean);

        AddCopy("RefundService");
        await Assert.That(await CiAsync(_corpus.Solution)).IsEqualTo(CliApp.Findings);
        await Assert.That(await CiAsync("baseline", _corpus.Solution)).IsEqualTo(CliApp.Clean);
        await Assert.That(await CiAsync(_corpus.Solution)).IsEqualTo(CliApp.Clean);
    }

    [Test]
    public async Task WrongBaseline_Fails()
    {
        await Assert.That(await CiAsync(_corpus.Solution, "--baseline", _corpus.File("absent.json"))).IsEqualTo(CliApp.Failed);
        await File.WriteAllTextAsync(Baseline, """{ "tool": "DupLens", "kind": "baseline", "schemaVersion": 99 }""");
        await Assert.That(await CiAsync(_corpus.Solution)).IsEqualTo(CliApp.Failed);
        await File.WriteAllTextAsync(Baseline, "{ <<<<<<< a merge conflict");
        await Assert.That(await CiAsync(_corpus.Solution)).IsEqualTo(CliApp.Failed);
    }

    [Test]
    public async Task NoProjects_IsAFailure() =>
        await Assert.That(await CiAsync(_corpus.Solution, "--project", "Nothing*")).IsEqualTo(CliApp.Failed);

    [Test]
    public async Task EverythingExcluded_IsNamed_AndAWrongListIsAFailure()
    {
        _corpus.Write("duplens.json", """{ "exclude": { "typo": "**/*.cs" } }""");
        await Assert.That(await CiAsync(_corpus.Solution)).IsEqualTo(CliApp.Failed);
        _corpus.Write("duplens.json", """{ "exclude": ["**/*.cs"] }""");
        await Assert.That(await CiAsync(_corpus.Solution)).IsEqualTo(CliApp.Clean);
    }

    [Test]
    public async Task IndexPath_MayHaveAnyCharacters_AndNoCacheLeavesNoFile()
    {
        string index = _corpus.File("a;b = 'c'/index.db");
        await Assert.That(await CliApp.RunAsync([_corpus.Solution, "--format", "json", "--index", index])).IsEqualTo(CliApp.Clean);
        await Assert.That(File.Exists(index)).IsTrue();
        string unused = _corpus.File("unused.db");
        await Assert.That(await CliApp.RunAsync([_corpus.Solution, "--format", "json", "--index", unused, "--no-cache", "--semantic", "--ollama-url", "http://127.0.0.1:1"])).IsEqualTo(CliApp.Clean);
        await Assert.That(File.Exists(unused)).IsFalse();
    }

    [Test]
    public async Task SolutionFilter_ChecksOnlyItsProjects()
    {
        _corpus.Write("Core.slnf", """{ "solution": { "path": "SampleCorp.slnx", "projects": [ "src\\SampleCorp.Core\\SampleCorp.Core.csproj" ] } }""");
        await Assert.That(await CliApp.RunAsync([_corpus.File("Core.slnf"), "--format", "json"])).IsEqualTo(CliApp.Clean);
        string json = await File.ReadAllTextAsync(_corpus.File(".duplens/report/duplens-report.json"));
        await Assert.That(json).Contains("SampleCorp.Core").And.DoesNotContain("LegacyPricing");
    }

    [Test]
    public async Task Hook_IsAddedOnce_AndRemoved()
    {
        await Assert.That(await CiAsync("install-hook", _corpus.Solution)).IsEqualTo(CliApp.Clean); // the copy is not in git yet
        await GitAsync("init", "-q");
        string hook = _corpus.File(".git/hooks/pre-commit");
        await Assert.That(await CiAsync("install-hook", _corpus.Solution)).IsEqualTo(CliApp.Clean);
        string first = await File.ReadAllTextAsync(hook);
        await Assert.That(first).StartsWith("#!/bin/sh\n# >>> duplens\n").And.Contains("duplens ci 'SampleCorp.slnx' || exit 1").And.DoesNotContain("\r");
        await Assert.That(await CiAsync("install-hook", _corpus.Solution)).IsEqualTo(CliApp.Clean);
        await Assert.That(await File.ReadAllTextAsync(hook)).IsEqualTo(first);
        await Assert.That(await CiAsync("install-hook", Root, "--remove")).IsEqualTo(CliApp.Clean);
        await Assert.That(File.Exists(hook)).IsFalse();

        const string foreign = "#!/usr/bin/env bash\nmake lint\nexit 0\n";
        await File.WriteAllTextAsync(hook, foreign);
        await CiAsync("install-hook", Root);
        await Assert.That(await File.ReadAllTextAsync(hook)).StartsWith("#!/usr/bin/env bash\n# >>> duplens\n").And.EndsWith("# <<< duplens\nmake lint\nexit 0\n");
        await CiAsync("install-hook", Root, "--remove");
        await Assert.That(await File.ReadAllTextAsync(hook)).IsEqualTo(foreign);

        await File.WriteAllTextAsync(hook, "#!/usr/bin/env pwsh\nWrite-Host 1\n");
        await Assert.That(await CiAsync("install-hook", Root)).IsEqualTo(CliApp.Failed);
        await Assert.That(await File.ReadAllTextAsync(hook)).IsEqualTo("#!/usr/bin/env pwsh\nWrite-Host 1\n");
        await GitAsync("config", "core.hooksPath", Path.GetTempPath());
        await Assert.That(await CiAsync("install-hook", Root)).IsEqualTo(CliApp.Failed);
    }

    private async Task GitAsync(params string[] args)
    {
        using var git = Process.Start(new ProcessStartInfo("git", args) { WorkingDirectory = Root })!;
        await git.WaitForExitAsync();
        await Assert.That(git.ExitCode).IsEqualTo(0);
    }

    public void Dispose() => _corpus.Dispose();
}
