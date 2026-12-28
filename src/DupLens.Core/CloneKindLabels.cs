namespace DupLens.Core;

/// <summary>Display names of the categories, shared by all reports.</summary>
public static class CloneKindLabels
{
    public static string Of(CloneFamily f) => f.HasWeakerMembers ? Strings.Kind_WithSimilar.With(Of(f.Kind)) : Of(f.Kind);

    public static string Of(CloneKind kind) => kind switch
    {
        CloneKind.ExactT1 => Strings.Kind_ExactT1,
        CloneKind.RenamedT2 => Strings.Kind_RenamedT2,
        CloneKind.ParametricT2P => Strings.Kind_ParametricT2P,
        CloneKind.GappedT3 => Strings.Kind_GappedT3,
        CloneKind.SemanticT4 => Strings.Kind_SemanticT4,
        CloneKind.ShapeOnly => Strings.Kind_ShapeOnly,
        CloneKind.BehaviorDivergent => Strings.Kind_BehaviorDivergent,
        CloneKind.GuardLike => Strings.Kind_GuardLike,
        CloneKind.SharedFile => Strings.Kind_SharedFile,
        CloneKind.FrameworkTemplate => Strings.Kind_FrameworkTemplate,
        _ => kind.ToString(),
    };
}
