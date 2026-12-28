namespace DupLens.Core;

/// <summary>Stable textual id of a family member: "Project · SymbolKey". Written to JSON reports and
/// read back from baselines, so the format must not change.</summary>
public static class MemberId
{
    private const string Separator = " · ";

    public static string Of(ExtractedUnit unit) => Of(unit.Info.ProjectName, unit.Info.SymbolKey);

    public static string Of(string project, string symbol) => project + Separator + symbol;

    /// <summary>Splits an id; without a separator the whole text is the symbol and the project is empty.</summary>
    public static (string Project, string Symbol) Split(string id)
    {
        int sep = id.IndexOf(Separator, StringComparison.Ordinal);
        return sep > 0 ? (id[..sep], id[(sep + Separator.Length)..]) : ("", id);
    }
}
