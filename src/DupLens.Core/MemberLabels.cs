namespace DupLens.Core;

/// <summary>Display labels for "Project · SymbolKey" member identifiers (subgroups, added members,
/// evidence pairs, edges). The method name comes from UnitInfo.Name when units are available —
/// local-function symbol keys encode the parent method, not the local name (review-48a3ede).
/// On a name collision the owning type is added, then file:line (or project without units) —
/// this also separates same-file overloads and same-type locals.</summary>
public static class MemberLabels
{
    public static IReadOnlyList<string> Format(IReadOnlyList<string> members, IReadOnlyList<ExtractedUnit>? units = null)
    {
        var lookup = units?
            .DistinctBy(MemberId.Of, StringComparer.Ordinal)
            .ToDictionary(MemberId.Of, u => u, StringComparer.Ordinal);

        var parsed = members.Select(m =>
        {
            var (project, type, symbolMethod) = Parse(m);
            ExtractedUnit? unit = null;
            lookup?.TryGetValue(m, out unit);
            return (Project: project, Type: type, Method: unit?.Info.Name ?? symbolMethod, Unit: unit);
        }).ToList();

        var nameCounts = parsed.GroupBy(p => p.Method, StringComparer.Ordinal)
            .ToDictionary(g => g.Key, g => g.Count(), StringComparer.Ordinal);
        var typedCounts = parsed.GroupBy(p => $"{p.Type}.{p.Method}", StringComparer.Ordinal)
            .ToDictionary(g => g.Key, g => g.Count(), StringComparer.Ordinal);

        var labels = new List<string>(members.Count);
        foreach (var p in parsed)
        {
            if (nameCounts[p.Method] == 1)
                labels.Add(p.Method);
            else if (typedCounts[$"{p.Type}.{p.Method}"] == 1)
                labels.Add($"{p.Type}.{p.Method}");
            else
            {
                string suffix = p.Unit is { } u
                    ? $"{Path.GetFileName(u.Info.FilePath)}:{u.Info.StartLine}"
                    : p.Project;
                labels.Add($"{p.Type}.{p.Method} ({suffix})");
            }
        }
        return labels;
    }

    /// <summary>The first labels and the number of the others: a family can have hundreds of members.</summary>
    public static string List(IReadOnlyList<string> members, IReadOnlyList<ExtractedUnit> units, int max = 8) =>
        string.Join(", ", Format(members, units).Take(max)) + (members.Count > max ? $" … +{members.Count - max}" : "");

    public static string ShortName(string member) => Parse(member).Method;

    private static (string Project, string Type, string Method) Parse(string member)
    {
        var (project, symbol) = MemberId.Split(member);
        string head = symbol.Split('(', '~')[0];
        int colon = head.IndexOf(':');
        if (colon >= 0) head = head[(colon + 1)..];
        string[] parts = head.Split('.');
        return (project, parts.Length > 1 ? parts[^2] : "", parts[^1]);
    }
}
