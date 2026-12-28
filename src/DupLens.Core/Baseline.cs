namespace DupLens.Core;

/// <summary>Which families count as duplicates for CI. Baseline comparison lives in FamilyComparison.</summary>
public static class Baseline
{
    public static bool IsLogical(CloneFamily f) => IsLogicalKind(f.Kind);

    public static bool IsLogicalKind(CloneKind kind) =>
        kind is not (CloneKind.ShapeOnly or CloneKind.BehaviorDivergent or CloneKind.GuardLike or CloneKind.SharedFile or CloneKind.FrameworkTemplate);
}
