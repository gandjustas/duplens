namespace DupLens.Core;

/// <summary>How test projects take part in the search.</summary>
public enum TestsMode { Separate, Include, Exclude }

public enum LoaderKind { Auto, MSBuild, Buildalyzer }

/// <summary>Units sent to the T4 stage: everything, or only those not covered by T1–T3.</summary>
public enum EmbedScope { Unclustered, All }

/// <summary>Informational findings in reports: counted by reason, or listed one by one as well.</summary>
public enum InformationalDetail { Summary, Full }

/// <summary>Exit-code policy for findings.</summary>
public enum FailOnPolicy { Any, None, New, Actionable }

/// <summary>The single parser for option values shared by all sources of settings.</summary>
public static class OptionValues
{
    public static readonly IReadOnlyList<string> ReportFormats = ["text", "console", "json", "sarif", "html"];

    /// <summary>Case-insensitive match against the enum names. Numeric values are rejected on purpose:
    /// Enum.TryParse would silently accept "--tests 1".</summary>
    public static T Parse<T>(string name, string value) where T : struct, Enum
    {
        foreach (var candidate in Enum.GetValues<T>())
            if (string.Equals(candidate.ToString(), value, StringComparison.OrdinalIgnoreCase))
                return candidate;
        string allowed = string.Join(" | ", Enum.GetNames<T>().Select(n => n.ToLowerInvariant()));
        throw new ConfigurationException(Strings.Config_OneOf.With(name, allowed, value));
    }

    /// <summary>Normalizes report formats to lower case and rejects unknown names.</summary>
    public static IReadOnlySet<string> ParseFormats(string name, IEnumerable<string> values)
    {
        var formats = values.Select(v => v.Trim().ToLowerInvariant()).Where(v => v.Length > 0).ToHashSet(StringComparer.Ordinal);
        foreach (string format in formats)
            if (!ReportFormats.Contains(format, StringComparer.Ordinal))
                throw new ConfigurationException(Strings.Config_OneOf.With(name, string.Join(" | ", ReportFormats), format));
        return formats.Count > 0 ? formats : throw new ConfigurationException(Strings.Config_Empty.With(name));
    }
}
