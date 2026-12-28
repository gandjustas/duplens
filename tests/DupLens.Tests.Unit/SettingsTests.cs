using System.CommandLine;
using System.Text.Json;
using DupLens.Cli;
using DupLens.Core;

namespace DupLens.Tests.Unit;

/// <summary>Settings of a run: defaults, then duplens.json, then DUPLENS_* variables, then options.</summary>
public sealed class SettingsTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "duplens-settings-" + Guid.NewGuid().ToString("N"));
    private readonly List<string> _variables = [];

    public SettingsTests()
    {
        Directory.CreateDirectory(_dir);
        File.WriteAllText(File_("App.slnx"), "<Solution />");
    }

    private string File_(string name) => Path.Combine(_dir, name);

    private static void Write(string path, string text) => File.WriteAllText(path, text);

    private void Config(string json) => Write(File_("duplens.json"), json);

    private void Variable(string name, string value)
    {
        _variables.Add(name);
        Environment.SetEnvironmentVariable(name, value);
    }

    private ScanSettings Resolve(params string[] args) => Resolve(ci: false, args);

    private ScanSettings Resolve(bool ci, params string[] args)
    {
        var options = new ScanCommandLine(ci);
        var command = new Command("run");
        options.AddTo(command);
        return options.Resolve(new RootCommand { command, CliApp.Lang }.Parse(["run", _dir, .. args]));
    }

    private string Problem(params string[] args)
    {
        try
        {
            Resolve(args);
        }
        catch (ConfigurationException ex)
        {
            return ex.Message;
        }
        return "";
    }

    [Test]
    public async Task Defaults_WhenNothingIsSet()
    {
        var s = Resolve();
        await Assert.That(s.Options with { Profile = null }).IsEqualTo(new ScanOptions(File_("App.slnx"), Tests: TestsMode.Exclude, SemanticBudget: TimeSpan.FromMinutes(10)));
        await Assert.That(s.FailOn).IsEqualTo(FailOnPolicy.None);
        await Assert.That(s.Formats.Order(StringComparer.Ordinal).SequenceEqual(["html", "json", "text"])).IsTrue();
        await Assert.That(s.OutDir).IsEqualTo(Path.Combine(_dir, ".duplens", "report"));
        await Assert.That(s.IndexPath).IsEqualTo(Path.Combine(_dir, ".duplens", "index.db"));
        await Assert.That(s.Notices).IsEmpty();
    }

    [Test]
    public async Task Ci_HasDefaultsOfItsOwn()
    {
        var s = Resolve(ci: true);
        await Assert.That(s.FailOn).IsEqualTo(FailOnPolicy.Actionable);
        await Assert.That(s.Formats.Order(StringComparer.Ordinal).SequenceEqual(["sarif", "text"])).IsTrue();
        await Assert.That(s.Options.CopySize).IsEqualTo(new ExtractSize(50, 3));
        await Assert.That(s.BaselinePath).IsNull();
        Write(File_("duplens.baseline.json"), "{}");
        await Assert.That(Resolve(ci: true).BaselinePath).IsEqualTo(File_("duplens.baseline.json"));
        await Assert.That(Resolve(ci: true, "--baseline", File_("absent.json")).BaselinePath).IsEqualTo(File_("absent.json")); // asked for, so it must exist
    }

    [Test]
    public async Task EverySource_OverridesTheWeakerOnes()
    {
        Config("""{ "minTokens": 40, "semantic": true, "model": "file", "ci": { "failOn": "new", "minTokens": 60 }, "detection": { "fanInCap": 5 } }""");
        var s = Resolve();
        await Assert.That((s.Options.MinTokens, s.Options.Semantic, s.Options.Model, s.Options.Profile!.FanInCap)).IsEqualTo((40, true, "file", 5));

        Variable("DUPLENS_MINTOKENS", "41");
        Variable("DUPLENS_SEMANTIC", "false");
        Variable("DUPLENS_DETECTION__FANINCAP", "6");
        Variable("DUPLENS_CI__MINTOKENS", "61");
        s = Resolve();
        await Assert.That((s.Options.MinTokens, s.Options.Semantic, s.Options.Model, s.Options.Profile!.FanInCap)).IsEqualTo((41, false, "file", 6));
        await Assert.That(Resolve(ci: true).Options.CopySize!.MinTokens).IsEqualTo(61);
        await Assert.That(Resolve(ci: true).FailOn).IsEqualTo(FailOnPolicy.Any); // "new" without a baseline

        s = Resolve("--min-tokens", "30", "--semantic", "--model", "option");
        await Assert.That((s.Options.MinTokens, s.Options.Semantic, s.Options.Model)).IsEqualTo((30, true, "option"));
        await Assert.That(Resolve(ci: true, "--fail-on", "none").FailOn).IsEqualTo(FailOnPolicy.None);
    }

    [Test]
    public async Task List_IsTakenWholeFromOneSource()
    {
        Config("""{ "exclude": ["a", "b", "c"], "format": ["json", "HTML"] }""");
        await Assert.That(Resolve().Options.Excludes!.SequenceEqual(["a", "b", "c"])).IsTrue();
        await Assert.That(Resolve().Formats.Order(StringComparer.Ordinal).SequenceEqual(["html", "json"])).IsTrue();
        Variable("DUPLENS_EXCLUDE", "d, e");
        await Assert.That(Resolve().Options.Excludes!.SequenceEqual(["d", "e"])).IsTrue();
        await Assert.That(Resolve("--exclude", "f").Options.Excludes!.SequenceEqual(["f"])).IsTrue();
        await Assert.That(Resolve("--format", "text,sarif").Formats.Order(StringComparer.Ordinal).SequenceEqual(["sarif", "text"])).IsTrue();
    }

    [Test]
    public async Task EmptyList_OverridesToo_AndNullDoesNot()
    {
        Variable("DUPLENS_EXCLUDE", " ");
        Config("""{ "exclude": ["a"], "minTokens": null }""");
        await Assert.That(Resolve().Options.MinTokens).IsEqualTo(30);
        Environment.SetEnvironmentVariable("DUPLENS_EXCLUDE", null);
        await Assert.That(Resolve().Options.Excludes!.Count).IsEqualTo(1);
        Config("""{ "exclude": [] }""");
        await Assert.That(Resolve().Options.Excludes ?? []).IsEmpty();
        Config("""{ "format": [] }""");
        await Assert.That(Problem()).Contains("duplens.json").And.Contains("format must not be empty");
    }

    [Test]
    public async Task Paths_OfTheFile_BelongToItsFolder()
    {
        Config("""{ "out": "reports", "ci": { "baseline": "eng/known.json" } }""");
        await Assert.That(Resolve().OutDir).IsEqualTo(File_("reports"));
        await Assert.That(Resolve(ci: true).BaselinePath).IsEqualTo(Path.Combine(_dir, "eng", "known.json"));
        await Assert.That(Resolve("--out", "reports").OutDir).IsEqualTo(Path.GetFullPath("reports"));
    }

    [Test]
    public async Task WrongValues_NameTheKeyAndTheSource()
    {
        Config("""{ "minTokens": "many", "minToken": 5, "tests": "exclude", "ci": { "failOnn": "any" } }""");
        string problem = Problem();
        await Assert.That(problem).Contains("duplens.json: minTokens must be a number, got 'many'")
            .And.Contains("unknown setting 'minToken'. Did you mean minTokens?").And.Contains("unknown setting 'ci.failOnn'. Did you mean ci.failOn?");
        Config("{}");
        Variable("DUPLENS_TESTS", "sometimes");
        await Assert.That(Problem()).Contains("DUPLENS_TESTS: tests must be");
        await Assert.That(Problem("--tests", "never")).Contains("--tests: tests must be");
        Environment.SetEnvironmentVariable("DUPLENS_TESTS", null);
        await Assert.That(Problem("--profile", "turbo")).Contains("--profile: profile must be strict | default | lenient");
        Config("""{ "minTokens": 5, }  // comments and commas are fine""");
        await Assert.That(Problem()).IsEqualTo("");
        Config("{ not json ");
        await Assert.That(Problem()).Contains(File_("duplens.json"));
    }

    /// <summary>The JSON provider would take the values of an object for a list: everything excluded, and the check is green.</summary>
    [Test]
    [Arguments("""{ "exclude": { "typo": "**/*.cs" } }""", "exclude must be a list")]
    [Arguments("""{ "exclude": { "0": "**/*.cs" } }""", "exclude must be a list")]
    [Arguments("""{ "exclude": {} }""", "exclude must be a list")]
    [Arguments("""{ "projects": [["Core"]] }""", "projects must be a list")]
    [Arguments("""{ "format": ["text", null] }""", "format must be a list")]
    [Arguments("""{ "minTokens": {} }""", "minTokens must be a single value")]
    [Arguments("""{ "minTokens": [40] }""", "minTokens must be a single value")]
    [Arguments("""{ "CI": { "format": { "a": "text" } } }""", "ci.format must be a list")]
    [Arguments("""{ "ci": "new" }""", "ci must be a section")]
    [Arguments("""{ "ci": ["new"] }""", "ci must be a section")]
    public async Task WrongStructure_IsAnErrorOnce(string json, string problem)
    {
        Config(json);
        await Assert.That(Problem()).Contains("duplens.json: " + problem);
        await Assert.That(Problem().Split('\n').Length).IsEqualTo(1);
        await Assert.That(await CliApp.RunAsync(["config", _dir])).IsEqualTo(CliApp.Failed);
    }

    [Test]
    public async Task VariableOfAListItem_NeedsANumber()
    {
        Variable("DUPLENS_EXCLUDE__TYPO", "**/*.cs");
        await Assert.That(Resolve().Options.Excludes ?? []).IsEmpty();
        await Assert.That(Resolve().Notices.Single()).Contains("DUPLENS_EXCLUDE__TYPO");
        Variable("DUPLENS_EXCLUDE__0", "a");
        await Assert.That(Resolve().Options.Excludes!.SequenceEqual(["a"])).IsTrue();
    }

    [Test]
    [Arguments("#!/bin/sh", true)]
    [Arguments("#! /bin/bash -e", true)]
    [Arguments("#!/usr/bin/env -S LANG=C zsh -e", true)]
    [Arguments("#!C:/Program/bin/bash.exe", true)]
    [Arguments("#!/usr/bin/env pwsh", false)]
    [Arguments("#!/usr/bin/pwsh -NoProfile", false)]
    [Arguments("#!/usr/bin/fish", false)]
    [Arguments("#!/usr/bin/env fish --private", false)]
    [Arguments("#!/usr/bin/env python3", false)]
    [Arguments("#!/usr/bin/env", false)]
    public async Task Hook_IsChangedOnlyForAShell(string first, bool isShell) =>
        await Assert.That(GitHook.With(first + "\necho 1\n", "BLOCK\n")).IsEqualTo(isShell ? first + "\nBLOCK\necho 1\n" : null);

    [Test]
    [Arguments("--tests", "1")]
    [Arguments("--loader", "magic")]
    [Arguments("--embed-scope", "some")]
    [Arguments("--fail-on", "maybe")]
    [Arguments("--format", "text,xml")]
    [Arguments("--informational", "some")]
    [Arguments("--dims", "0")]
    [Arguments("--semantic-minutes", "-1")]
    [Arguments("--config", "absent.json")]
    [Arguments("--lang", "fr")]
    public async Task InvalidOptions_Throw(string option, string value) => await Assert.That(Problem(option, value)).IsNotEqualTo("");

    [Test]
    public async Task UnknownVariable_IsOnlyANotice()
    {
        Variable("DUPLENS_MINTOKEN", "5");
        await Assert.That(Resolve().Notices.Single(n => n.Contains("MINTOKEN", StringComparison.Ordinal))).Contains("Did you mean DUPLENS_MINTOKENS?");
    }

    [Test]
    public async Task SpecialOptions()
    {
        Config("""{ "tests": "include", "semanticMinutes": 45, "jsonDetails": true }""");
        await Assert.That(Resolve("--no-tests", "--tests", "include").Options.Tests).IsEqualTo(TestsMode.Exclude);
        await Assert.That(Resolve().Options.SemanticBudget).IsEqualTo(TimeSpan.FromMinutes(45));
        await Assert.That(Resolve("--semantic-minutes", "0").Options.SemanticBudget).IsNull();
        await Assert.That(Resolve().JsonDetails).IsTrue();
        await Assert.That(Resolve("--json-details:false").JsonDetails).IsFalse();
        await Assert.That(Resolve("--fail-on", "new").Notices).HasSingleItem();
    }

    [Test]
    public async Task Folder_NeedsExactlyOneSolution()
    {
        Write(File_("Other.csproj"), "<Project />");
        await Assert.That(() => Resolve()).Throws<InvalidOperationException>().WithMessageContaining("App.slnx, Other.csproj", StringComparison.Ordinal);
        File.Delete(File_("App.slnx"));
        await Assert.That(Resolve().Options.Path).IsEqualTo(File_("Other.csproj"));
        File.Delete(File_("Other.csproj"));
        await Assert.That(() => Resolve()).Throws<InvalidOperationException>().WithMessageContaining(".slnf", StringComparison.Ordinal);
    }

    [Test]
    public async Task SolutionFilter_OpensTheSolutionWithItsProjects()
    {
        Directory.CreateDirectory(File_("sub"));
        string filter = Path.Combine(_dir, "sub", "Part.slnf");
        Write(filter, """{ "solution": { "path": "..\\App.slnx", "projects": [ "src\\A\\A.csproj" ] } }""");
        var (solution, projects) = SolutionPath.OpenFilter(filter);
        await Assert.That(solution).IsEqualTo(File_("App.slnx"));
        var options = new ScanOptions(solution, SolutionProjects: projects);
        await Assert.That(options.IncludesProject("A", Path.Combine(_dir, "src", "A", "A.csproj"))).IsTrue();
        await Assert.That(options.IncludesProject("B", Path.Combine(_dir, "src", "B", "B.csproj"))).IsFalse();
        Write(filter, """{ "solution": 5 }""");
        await Assert.That(() => SolutionPath.OpenFilter(filter)).Throws<InvalidDataException>();
    }

    [Test]
    public async Task ConfigCommand_CreatesAValidFile_ThenChecksIt()
    {
        string file = File_("duplens.json");
        await Assert.That(await CliApp.RunAsync(["config", _dir])).IsEqualTo(CliApp.Clean);
        string created = await File.ReadAllTextAsync(file);
        await Assert.That(await CliApp.RunAsync(["config", _dir])).IsEqualTo(CliApp.Clean);
        await Assert.That(await File.ReadAllTextAsync(file)).IsEqualTo(created);

        var fromFile = Resolve();
        var fromFileCi = Resolve(ci: true);
        File.Delete(file);
        await Assert.That(fromFile.Options with { Excludes = null }).IsEqualTo(Resolve().Options);
        await Assert.That(fromFile.Formats.SetEquals(Resolve().Formats)).IsTrue();
        await Assert.That((fromFileCi.FailOn, fromFileCi.Options.CopySize)).IsEqualTo((Resolve(ci: true).FailOn, Resolve(ci: true).Options.CopySize));

        Config("""{ "tests": 5 }""");
        await Assert.That(await CliApp.RunAsync(["config", _dir])).IsEqualTo(CliApp.Failed);
        await Assert.That(await CliApp.RunAsync(["config", File_("absent/deep")])).IsEqualTo(CliApp.Failed);
    }

    [Test]
    public async Task Schema_KnowsEverySetting()
    {
        string root = Path.Combine(Path.GetDirectoryName(ThisFile())!, "..", "..");
        using var schema = JsonDocument.Parse(await File.ReadAllTextAsync(Path.Combine(root, "docs", "duplens.schema.json")));
        var keys = Names(schema.RootElement, "").Order(StringComparer.Ordinal).ToList();
        await Assert.That(string.Join(' ', keys)).IsEqualTo(string.Join(' ', SettingKey.All.Select(k => k.Name).Order(StringComparer.Ordinal)));

        static IEnumerable<string> Names(JsonElement element, string prefix) =>
            element.GetProperty("properties").EnumerateObject().Where(p => p.Name != "$schema")
                .SelectMany(p => p.Value.TryGetProperty("properties", out _) ? Names(p.Value, p.Name + ":") : [prefix + p.Name]);
        static string ThisFile([System.Runtime.CompilerServices.CallerFilePath] string path = "") => path;
    }

    [Test]
    public async Task CommandLine_HelpAndErrors()
    {
        await Assert.That(await CliApp.RunAsync([])).IsEqualTo(CliApp.Clean);
        await Assert.That(await CliApp.RunAsync(["--lang", "en"])).IsEqualTo(CliApp.Clean);
        await Assert.That(await CliApp.RunAsync(["--no-such-option"])).IsEqualTo(CliApp.Failed);
        await Assert.That(await CliApp.RunAsync([File_("Absent.slnx")])).IsEqualTo(CliApp.Failed);
    }

    public void Dispose()
    {
        foreach (string name in _variables) Environment.SetEnvironmentVariable(name, null);
        Directory.Delete(_dir, recursive: true);
    }
}
