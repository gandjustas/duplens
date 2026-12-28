namespace DupLens.Core;

/// <summary>Findings that are not refactoring targets, folded by the reason they were set aside.</summary>
public sealed record InformationalGroup(CloneKind Kind, string Reason, IReadOnlyList<CloneFamily> Families)
{
    /// <summary>Families with a common fragment worth moving. They stay informational: the methods as a whole differ.</summary>
    public IReadOnlyList<CloneFamily> WithFragment =>
        Families.Where(f => f.Advice is { Fragment: not null, Action: not RefactoringAction.KeepSeparate }).ToList();

    public int Methods => Families.SelectMany(f => f.Members).DistinctBy(m => m.Info).Count();
}

public static class InformationalSummary
{
    public static IReadOnlyList<InformationalGroup> Of(IEnumerable<CloneFamily> families) =>
        families.Where(f => !Baseline.IsLogical(f) && !NearCopy.IsRaised(f)).GroupBy(f => f.Kind)
            .Select(g => new InformationalGroup(g.Key, Reason(g.Key), g.OrderByDescending(f => f.Priority).ToList()))
            .OrderByDescending(g => g.Families.Count).ThenBy(g => g.Kind).ToList();

    internal static string Reason(CloneKind kind) => kind switch
    {
        CloneKind.BehaviorDivergent => Strings.Reason_BehaviorDivergent,
        CloneKind.ShapeOnly => Strings.Reason_ShapeOnly,
        CloneKind.GuardLike => Strings.Reason_GuardLike,
        CloneKind.SharedFile => Strings.Reason_SharedFile,
        CloneKind.FrameworkTemplate => Strings.Reason_FrameworkTemplate,
        _ => "",
    };
}
