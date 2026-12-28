namespace DupLens.Core;

/// <summary>Everything that duplens.json, a DUPLENS_ variable or an option can set. The names of the properties are the keys.
/// A field that no source sets is null.</summary>
public sealed record DupLensConfig
{
    public string? Lang { get; init; }             // en | ru
    public string? Profile { get; init; }          // strict | default | lenient
    public string? Loader { get; init; }           // auto | msbuild | buildalyzer
    public string? Tests { get; init; }            // exclude | separate | include
    public string[]? Exclude { get; init; }
    public string[]? Projects { get; init; }
    public int? MinTokens { get; init; }
    public int? MinStatements { get; init; }
    public bool? Semantic { get; init; }
    public string? OllamaUrl { get; init; }
    public string? Model { get; init; }
    public int? Dims { get; init; }
    public string? EmbedScope { get; init; }       // all | unclustered
    public int? SemanticMinutes { get; init; }     // time budget of T4, 0 = unlimited
    public string[]? Format { get; init; }         // text | console | json | sarif | html
    public bool? JsonDetails { get; init; }        // detection features in the JSON report
    public string? Informational { get; init; }    // summary | full
    public string? FailOn { get; init; }           // none | any | new | actionable
    public string? Baseline { get; init; }
    public string? Out { get; init; }
    public string? Index { get; init; }
    public bool? NoCache { get; init; }
    public bool? StrictLoad { get; init; }
    public bool? Verbose { get; init; }
    public CiConfig? Ci { get; init; }
    public DetectionOverrides? Detection { get; init; }
}

/// <summary>What "duplens ci" does differently from an ordinary run.</summary>
public sealed record CiConfig
{
    public string? FailOn { get; init; }
    public int? MinTokens { get; init; }           // a shorter copy does not fail the build
    public int? MinStatements { get; init; }
    public string? Baseline { get; init; }
    public string[]? Format { get; init; }
    public bool? StrictLoad { get; init; }
}

/// <summary>Per-field overrides on top of the preset (same names as DetectionProfile, camelCase).</summary>
public sealed record DetectionOverrides
{
    public double? StructWeight { get; init; }
    public double? TokenWeight { get; init; }
    public double? ApiWeight { get; init; }
    public double? T3TokenGate { get; init; }
    public double? T3StructGate { get; init; }
    public double? SubsetContainmentGate { get; init; }
    public double? SubsetTokenGate { get; init; }
    public double? ShapeOnlyApiGate { get; init; }
    public double? T4CosGate { get; init; }
    public double? T4StructGate { get; init; }
    public double? T4ApiGate { get; init; }
    public double? T4MinStruct { get; init; }
    public double? CosCandidateGate { get; init; }
    public int? FanInCap { get; init; }
}

public sealed class ConfigurationException(string message, Exception? inner = null) : Exception(message, inner);

public static class Configuration
{
    public const string DefaultFileName = "duplens.json";

    /// <summary>Auto-discovery: duplens.json next to the solution/project file.</summary>
    public static string? FindDefault(string solutionDir)
    {
        string path = Path.Combine(solutionDir, DefaultFileName);
        return File.Exists(path) ? path : null;
    }

    /// <summary>The preset, then per-field detection overrides.</summary>
    public static DetectionProfile ResolveProfile(DupLensConfig config) =>
        Apply(DetectionProfile.ByName(config.Profile) ?? throw new ConfigurationException(Strings.Config_OneOf.With("profile", Profiles, config.Profile)),
            config.Detection);

    private static DetectionProfile Apply(DetectionProfile p, DetectionOverrides? o)
    {
        if (o is null) return p;
        if (o.StructWeight is { } sw) p = p with { StructWeight = sw };
        if (o.TokenWeight is { } tw) p = p with { TokenWeight = tw };
        if (o.ApiWeight is { } aw) p = p with { ApiWeight = aw };
        if (o.T3TokenGate is { } t3t) p = p with { T3TokenGate = t3t };
        if (o.T3StructGate is { } t3s) p = p with { T3StructGate = t3s };
        if (o.SubsetContainmentGate is { } sc) p = p with { SubsetContainmentGate = sc };
        if (o.SubsetTokenGate is { } st) p = p with { SubsetTokenGate = st };
        if (o.ShapeOnlyApiGate is { } so) p = p with { ShapeOnlyApiGate = so };
        if (o.T4CosGate is { } t4c) p = p with { T4CosGate = t4c };
        if (o.T4StructGate is { } t4s) p = p with { T4StructGate = t4s };
        if (o.T4ApiGate is { } t4a) p = p with { T4ApiGate = t4a };
        if (o.T4MinStruct is { } t4m) p = p with { T4MinStruct = t4m };
        if (o.CosCandidateGate is { } cc) p = p with { CosCandidateGate = cc };
        if (o.FanInCap is { } cap) p = p with { FanInCap = cap };
        return p;
    }

    private const string Profiles = "strict | default | lenient";

    /// <summary>Wrong values with their keys, whatever source they come from.</summary>
    public static IEnumerable<(string Key, string Problem)> Validate(DupLensConfig c)
    {
        var problems = new List<(string, string)>();
        void Check(string key, bool valid, string problem)
        {
            if (!valid) problems.Add((key, problem));
        }
        void Parse(string key, object? value, Action<string> parse)
        {
            if (value is null) return;
            try
            {
                parse(key);
            }
            catch (ConfigurationException ex)
            {
                problems.Add((key, ex.Message));
            }
        }

        Check("lang", c.Lang is null || Language.IsKnown(c.Lang), Strings.Config_OneOf.With("lang", "en | ru", c.Lang));
        Check("profile", c.Profile is null || DetectionProfile.ByName(c.Profile) is not null, Strings.Config_OneOf.With("profile", Profiles, c.Profile));
        Parse("loader", c.Loader, key => OptionValues.Parse<LoaderKind>(key, c.Loader!));
        Parse("tests", c.Tests, key => OptionValues.Parse<TestsMode>(key, c.Tests!));
        Parse("embedScope", c.EmbedScope, key => OptionValues.Parse<EmbedScope>(key, c.EmbedScope!));
        Parse("informational", c.Informational, key => OptionValues.Parse<InformationalDetail>(key, c.Informational!));
        Parse("failOn", c.FailOn, key => OptionValues.Parse<FailOnPolicy>(key, c.FailOn!));
        Parse("format", c.Format, key => OptionValues.ParseFormats(key, c.Format!));
        Parse("ci:failOn", c.Ci?.FailOn, key => OptionValues.Parse<FailOnPolicy>(key, c.Ci!.FailOn!));
        Parse("ci:format", c.Ci?.Format, key => OptionValues.ParseFormats(key, c.Ci!.Format!));
        foreach (var (key, value) in new (string, int?)[]
        {
            ("minTokens", c.MinTokens), ("minStatements", c.MinStatements), ("dims", c.Dims),
            ("ci:minTokens", c.Ci?.MinTokens), ("ci:minStatements", c.Ci?.MinStatements),
        })
            Check(key, value is null or > 0, Strings.Config_Positive.With(key, value));
        Check("semanticMinutes", c.SemanticMinutes is null or (>= 0 and <= ScanOptions.MaxSemanticMinutes),
            Strings.Config_Range.With("semanticMinutes", 0, ScanOptions.MaxSemanticMinutes, c.SemanticMinutes));
        if (c.Detection is not { } d) return problems;

        foreach (var (key, value) in new (string, double?)[]
        {
            ("structWeight", d.StructWeight), ("tokenWeight", d.TokenWeight), ("apiWeight", d.ApiWeight),
            ("t3TokenGate", d.T3TokenGate), ("t3StructGate", d.T3StructGate),
            ("subsetContainmentGate", d.SubsetContainmentGate), ("subsetTokenGate", d.SubsetTokenGate),
            ("shapeOnlyApiGate", d.ShapeOnlyApiGate), ("t4CosGate", d.T4CosGate),
            ("t4StructGate", d.T4StructGate), ("t4ApiGate", d.T4ApiGate),
            ("t4MinStruct", d.T4MinStruct), ("cosCandidateGate", d.CosCandidateGate),
        })
            Check("detection:" + key, value is null or (>= 0 and <= 1), Strings.Config_Range.With("detection:" + key, 0, 1, value));
        Check("detection:fanInCap", d.FanInCap is null or >= 0, Strings.Config_Range.With("detection:fanInCap", 0, int.MaxValue, d.FanInCap));
        return problems;
    }
}
