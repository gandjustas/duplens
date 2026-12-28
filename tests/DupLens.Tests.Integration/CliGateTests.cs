using DupLens.Cli;

namespace DupLens.Tests.Integration;

/// <summary>Exit codes of "duplens" as a CI job sees them. SampleCorp holds one family of three
/// extractable copies: CalculateTotal, ComputeAmount and LegacyPricing.CalculateTotal.</summary>
[ParallelLimiter<MsBuildLimit>]
public sealed class CliGateTests : IDisposable
{
    private readonly CorpusCopy _corpus = new();

    private async Task<string> BaselineAsync()
    {
        await Assert.That(await _corpus.ScanAsync("--fail-on", "none")).IsEqualTo(CliApp.Clean);
        string baseline = _corpus.File("baseline.json");
        File.Move(_corpus.File("out/duplens-report.json"), baseline);
        return baseline;
    }

    private Task<int> GateAsync(string policy, string baseline) => _corpus.ScanAsync("--fail-on", policy, "--baseline", baseline);

    [Test]
    public async Task UnchangedCode_FailsOnlyUnderAny()
    {
        string baseline = await BaselineAsync();
        await Assert.That(await GateAsync("new", baseline)).IsEqualTo(CliApp.Clean);
        await Assert.That(await GateAsync("actionable", baseline)).IsEqualTo(CliApp.Clean);
        await Assert.That(await GateAsync("none", baseline)).IsEqualTo(CliApp.Clean);
        await Assert.That(await GateAsync("any", baseline)).IsEqualTo(CliApp.Findings);
    }

    [Test]
    public async Task RemovingOneOfThreeCopies_Passes()
    {
        string baseline = await BaselineAsync();
        File.Delete(_corpus.File("src/SampleCorp.Core/Invoicing.cs"));
        await Assert.That(await GateAsync("new", baseline)).IsEqualTo(CliApp.Clean);
        await Assert.That(await GateAsync("actionable", baseline)).IsEqualTo(CliApp.Clean);
    }

    [Test]
    public async Task RenamingACopy_Passes()
    {
        string baseline = await BaselineAsync();
        _corpus.Edit("src/SampleCorp.Core/Invoicing.cs", "ComputeAmount", "ComputeInvoiceAmount");
        await Assert.That(await GateAsync("new", baseline)).IsEqualTo(CliApp.Clean);
        await Assert.That(await GateAsync("actionable", baseline)).IsEqualTo(CliApp.Clean);
    }

    [Test]
    public async Task AddingACopy_Fails()
    {
        string baseline = await BaselineAsync();
        string copy = await File.ReadAllTextAsync(_corpus.File("src/SampleCorp.Core/Invoicing.cs"));
        await File.WriteAllTextAsync(_corpus.File("src/SampleCorp.Core/Refunds.cs"), copy.Replace("InvoiceService", "RefundService", StringComparison.Ordinal));
        await Assert.That(await GateAsync("new", baseline)).IsEqualTo(CliApp.Findings);
        await Assert.That(await GateAsync("actionable", baseline)).IsEqualTo(CliApp.Findings);
    }

    [Test]
    public async Task InvalidArguments_ReturnFailed()
    {
        await Assert.That(await _corpus.ScanAsync("--fail-on", "maybe")).IsEqualTo(CliApp.Failed);
        await Assert.That(await _corpus.ScanAsync("--tests", "sometimes")).IsEqualTo(CliApp.Failed);
        await Assert.That(await _corpus.ScanAsync("--baseline", _corpus.File("absent.json"))).IsEqualTo(CliApp.Failed);
    }

    [Test]
    public async Task StrictLoad_HealthySolution_Passes()
    {
        await Assert.That(await _corpus.ScanAsync("--strict-load", "--fail-on", "none")).IsEqualTo(CliApp.Clean);
        await Assert.That(await _corpus.ScanAsync("--strict-load", "--fail-on", "none")).IsEqualTo(CliApp.Clean); // warm
        await Assert.That(await _corpus.ScanAsync("--strict-load", "--fail-on", "none", "--no-cache")).IsEqualTo(CliApp.Clean);
    }

    [Test]
    public async Task StrictLoad_MissingProject_FailsOnColdAndRepeatedScan()
    {
        _corpus.Edit("SampleCorp.slnx", "</Solution>", "<Project Path=\"src/Gone/Gone.csproj\" /></Solution>");
        await Assert.That(await _corpus.ScanAsync("--strict-load", "--fail-on", "none")).IsEqualTo(CliApp.PartialLoad);
        await Assert.That(await _corpus.ScanAsync("--strict-load", "--fail-on", "none")).IsEqualTo(CliApp.PartialLoad);
        await Assert.That(await _corpus.ScanAsync("--strict-load", "--fail-on", "none", "--no-cache")).IsEqualTo(CliApp.PartialLoad);
        await Assert.That(await _corpus.ScanAsync("--fail-on", "none")).IsEqualTo(CliApp.Clean);
    }

    /// <summary>MSBuildWorkspace reports build warnings as failures. Advice about packages does not make the load partial.</summary>
    [Test]
    [Arguments("Package 'A' 1.0.0 has a known high severity vulnerability, https://github.com/advisories/GHSA-5crp-9r3c-p9vr", CliApp.Clean)]
    [Arguments("Package A 1.0.0 was not found", CliApp.PartialLoad)]
    public async Task StrictLoad_BuildWarning_FailsUnlessItIsPackageAdvice(string warning, int expected)
    {
        _corpus.Edit("src/SampleCorp.Core/SampleCorp.Core.csproj", "</Project>",
            $"<Target Name=\"Warn\" BeforeTargets=\"ResolveAssemblyReferences\"><Warning Text=\"{warning}\" /></Target></Project>");
        await Assert.That(await _corpus.ScanAsync("--strict-load", "--fail-on", "none")).IsEqualTo(expected);
    }

    [Test]
    public async Task StrictLoad_UnresolvedReference_FailsUntilFixed()
    {
        string orders = _corpus.File("src/SampleCorp.Core/Orders.cs");
        string source = await File.ReadAllTextAsync(orders);
        await File.WriteAllTextAsync(orders, "using Missing.Package;\n" + source);
        await Assert.That(await _corpus.ScanAsync("--strict-load", "--fail-on", "none")).IsEqualTo(CliApp.PartialLoad);
        await Assert.That(await _corpus.ScanAsync("--strict-load", "--fail-on", "none")).IsEqualTo(CliApp.PartialLoad);
        await File.WriteAllTextAsync(orders, source);
        await Assert.That(await _corpus.ScanAsync("--strict-load", "--fail-on", "none")).IsEqualTo(CliApp.Clean);
    }

    [Test]
    public async Task CacheCommands_ResolveIndexBySolution_AndDoNotCreateOne()
    {
        Task<int> CacheAsync(params string[] args) => CliApp.Build().Parse(["cache", .. args]).InvokeAsync();
        string index = ScanCommandLine.DefaultIndexPath(Path.GetDirectoryName(_corpus.Solution)!);
        await Assert.That(await CacheAsync("stats", _corpus.Solution)).IsEqualTo(CliApp.Clean);
        await Assert.That(File.Exists(index)).IsFalse();

        await _corpus.ScanAsync("--fail-on", "none", "--index", index);
        await Assert.That(await CacheAsync("clear", _corpus.Solution)).IsEqualTo(CliApp.Clean);
        using var cache = new Storage.SqliteUnitCache(index);
        await Assert.That(cache.Stats().Units).IsEqualTo(0);
        await Assert.That(cache.LoadProjects()).IsEmpty();
    }

    public void Dispose() => _corpus.Dispose();
}
