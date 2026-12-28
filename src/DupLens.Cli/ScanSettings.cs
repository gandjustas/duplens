using System.CommandLine;
using System.Globalization;
using DupLens.Core;

namespace DupLens.Cli;

/// <summary>Everything one run needs, from all sources of settings.</summary>
/// <param name="Path">The solution, filter or project that was asked for; settings and results belong to its folder.</param>
public sealed record ScanSettings(
    string Path, ScanOptions Options, FailOnPolicy FailOn, IReadOnlySet<string> Formats, string? BaselinePath, string OutDir,
    string IndexPath, bool NoCache, bool StrictLoad, bool Verbose, bool JsonDetails, InformationalDetail Informational,
    IReadOnlyList<string> Notices)
{
    public string Folder => System.IO.Path.GetDirectoryName(Path)!;
}

/// <summary>Options of a run. They have no defaults of their own: a default is the weakest source of <see cref="LayeredSettings"/>.</summary>
public sealed class ScanCommandLine
{
    private readonly bool _ci;
    private readonly Dictionary<string, string?> _defaults = DefaultsFor(".");
    private readonly List<(string Key, Option Option, Func<ParseResult, IReadOnlyList<string>> Values)> _options = [];
    private readonly Option<bool> _noTests;
    private readonly Option<string?> _config;

    public Argument<string?> Path { get; } = new("path") { Arity = ArgumentArity.ZeroOrOne, Description = Strings.Option_Path };

    /// <param name="ci">The options of "duplens ci": format, baseline and the rules of failing are in the section "ci".</param>
    public ScanCommandLine(bool ci = false)
    {
        _ci = ci;
        Text("tests", "--tests", Strings.Option_Tests);
        _noTests = new Option<bool>("--no-tests") { Description = Strings.Option_NoTests };
        List("projects", "--project", Strings.Option_Project, "-p");
        List("exclude", "--exclude", Strings.Option_Exclude);
        List(Gate("format"), "--format", Strings.Option_Format);
        Text("out", "--out", Strings.Option_Out);
        Text("informational", "--informational", Strings.Option_Informational);
        Flag("jsonDetails", "--json-details", Strings.Option_JsonDetails);
        Text(Gate("failOn"), "--fail-on", Strings.Option_FailOn);
        Text(Gate("baseline"), "--baseline", Strings.Option_Baseline);
        Flag(Gate("strictLoad"), "--strict-load", Strings.Option_StrictLoad);
        Text("profile", "--profile", Strings.Option_Profile);
        Number("minTokens", "--min-tokens", Strings.Option_MinTokens);
        Number("minStatements", "--min-statements", Strings.Option_MinStatements);
        Text("loader", "--loader", Strings.Option_Loader);
        Text("index", "--index", Strings.Option_Index);
        Flag("noCache", "--no-cache", Strings.Option_NoCache);
        Flag("semantic", "--semantic", Strings.Option_Semantic);
        Text("ollamaUrl", "--ollama-url", Strings.Option_OllamaUrl);
        Text("model", "--model", Strings.Option_Model);
        Number("dims", "--dims", Strings.Option_Dims);
        Text("embedScope", "--embed-scope", Strings.Option_EmbedScope);
        Number("semanticMinutes", "--semantic-minutes", Strings.Option_SemanticMinutes);
        _config = new Option<string?>("--config") { Description = Strings.Option_Config };
        Flag("verbose", "--verbose", Strings.Option_Verbose, "-v");
    }

    public void AddTo(Command command)
    {
        command.Add(Path);
        foreach (var (_, option, _) in _options) command.Add(option);
        command.Add(_noTests);
        command.Add(_config);
    }

    /// <summary>The weakest source. Results go next to the solution.</summary>
    public static Dictionary<string, string?> DefaultsFor(string folder)
    {
        var options = new ScanOptions("");
        string Of(IFormattable number) => number.ToString(null, CultureInfo.InvariantCulture);
        return new Dictionary<string, string?>(StringComparer.Ordinal)
        {
            ["profile"] = "default",
            ["loader"] = "auto",
            ["tests"] = "exclude",
            ["minTokens"] = Of(options.MinTokens),
            ["minStatements"] = Of(options.MinStatements),
            ["semantic"] = "false",
            ["ollamaUrl"] = options.OllamaUrl,
            ["model"] = options.Model,
            ["dims"] = Of(options.Dims),
            ["embedScope"] = "unclustered",
            ["semanticMinutes"] = "10",
            ["format"] = "text,html,json",
            ["jsonDetails"] = "false",
            ["informational"] = "summary",
            ["failOn"] = "none",
            ["out"] = System.IO.Path.Combine(folder, StateFolder.Name, "report"),
            ["index"] = DefaultIndexPath(folder),
            ["noCache"] = "false",
            ["strictLoad"] = "false",
            ["verbose"] = "false",
            ["ci:failOn"] = "actionable",
            ["ci:minTokens"] = Of(ExtractSize.Default.MinTokens),
            ["ci:minStatements"] = Of(ExtractSize.Default.MinStatements),
            ["ci:baseline"] = System.IO.Path.Combine(folder, DefaultBaseline),
            ["ci:format"] = "text,sarif",
            ["ci:strictLoad"] = "false",
        };
    }

    public const string DefaultBaseline = "duplens.baseline.json";

    public static string DefaultIndexPath(string folder) => System.IO.Path.Combine(folder, StateFolder.Name, "index.db");

    /// <exception cref="ConfigurationException">Unreadable config or an invalid value in any source.</exception>
    public ScanSettings Resolve(ParseResult parsed)
    {
        string target = SolutionPath.Resolve(parsed.GetValue(Path) ?? ".");
        string folder = System.IO.Path.GetDirectoryName(target)!;
        var given = _options.Where(o => parsed.GetResult(o.Option) is { Implicit: false })
            .ToDictionary(o => o.Key, o => (o.Option.Name, o.Values(parsed)), StringComparer.Ordinal);
        if (parsed.GetValue(_noTests)) given["tests"] = (_noTests.Name, ["exclude"]);
        if (parsed.GetValue(CliApp.Lang) is { } lang) given["lang"] = (CliApp.Lang.Name, [lang]);
        var layers = LayeredSettings.Build(DefaultsFor(folder), parsed.GetValue(_config) ?? Configuration.FindDefault(folder), given);
        if (layers.Config.Lang is not null) Language.Use(layers.Config.Lang);
        return Of(target, layers);
    }

    private ScanSettings Of(string target, LayeredSettings layers)
    {
        var c = layers.Config;
        var ci = c.Ci!;
        var notices = layers.Notices.ToList();
        var failOn = OptionValues.Parse<FailOnPolicy>("failOn", _ci ? ci.FailOn! : c.FailOn!);
        string? baseline = _ci ? ci.Baseline : c.Baseline;
        // A gate without a baseline is normal for a project that has used DupLens from the start.
        if (_ci && !layers.IsSet("ci:baseline") && !File.Exists(baseline)) baseline = null;
        if (failOn == FailOnPolicy.New && baseline is null)
        {
            if (!_ci) notices.Add(Strings.Scan_NewWithoutBaseline);
            failOn = FailOnPolicy.Any;
        }

        var (solution, projects) = SolutionPath.OpenFilter(target);
        var options = new ScanOptions(solution,
            OptionValues.Parse<LoaderKind>("loader", c.Loader!), c.MinTokens!.Value, c.MinStatements!.Value,
            OptionValues.Parse<TestsMode>("tests", c.Tests!), c.Exclude, c.Projects, c.Semantic!.Value, c.OllamaUrl!, c.Model!, c.Dims!.Value,
            OptionValues.Parse<EmbedScope>("embedScope", c.EmbedScope!), Configuration.ResolveProfile(c),
            c.SemanticMinutes == 0 ? null : TimeSpan.FromMinutes(c.SemanticMinutes!.Value), projects,
            _ci ? new ExtractSize(ci.MinTokens!.Value, ci.MinStatements!.Value) : null);
        return new ScanSettings(target, options, failOn, OptionValues.ParseFormats("format", _ci ? ci.Format! : c.Format!), baseline, c.Out!, c.Index!,
            c.NoCache!.Value, _ci ? ci.StrictLoad!.Value : c.StrictLoad!.Value, c.Verbose!.Value, c.JsonDetails!.Value,
            OptionValues.Parse<InformationalDetail>("informational", c.Informational!), notices);
    }

    private string Gate(string key) => _ci ? "ci:" + key : key;

    private void Text(string key, string name, string description) => Add(key, new Option<string>(name), description, v => [v]);

    private void Number(string key, string name, string description) =>
        Add(key, new Option<int>(name), description, v => [v.ToString(CultureInfo.InvariantCulture)]);

    private void Flag(string key, string name, string description, params string[] aliases) =>
        Add(key, new Option<bool>(name, aliases), description, v => [v ? "true" : "false"], showDefault: false);

    private void List(string key, string name, string description, params string[] aliases) =>
        Add(key, new Option<string[]>(name, aliases) { AllowMultipleArgumentsPerToken = key is "projects" or "exclude" }, description, v => v);

    private void Add<T>(string key, Option<T> option, string description, Func<T, IReadOnlyList<string>> values, bool showDefault = true)
    {
        bool isPath = key is "out" or "index" or "ci:baseline"; // their defaults depend on the solution and are in the text
        option.Description = showDefault && !isPath && _defaults.GetValueOrDefault(key) is { } value ? $"{description} [{value}]" : description;
        _options.Add((key, option, parsed => values(parsed.GetValue(option)!)));
    }
}
