using DupLens.Core;

namespace DupLens.Reporting;

/// <summary>Messages every report must show: findings are incomplete when a budget was hit or part of
/// the solution was not loaded.</summary>
public static class ReportMessages
{
    private const int MaxLoadIssues = 5;

    public static IReadOnlyList<string> Of(ScanResult result)
    {
        var messages = result.Warnings.ToList();
        var issues = result.LoadIssues ?? [];
        messages.AddRange(issues.Take(MaxLoadIssues).Select(i =>
            Strings.Load_Incomplete.With(i.Project is { } project ? project + ". " : "", i.Message)));
        if (issues.Count > MaxLoadIssues)
            messages.Add(Strings.Load_More.With(issues.Count - MaxLoadIssues));
        return messages;
    }

    /// <summary>T4 status, coverage by search area with skip reasons, and what happened to compared pairs.</summary>
    public static IReadOnlyList<string> Semantic(ScanResult result)
    {
        if (result.SemanticStatus == SemanticStatus.Disabled) return [];
        var lines = new List<string> { $"T4: {result.SemanticStatus}. {result.SemanticWarning}".TrimEnd() };
        lines.AddRange((result.SemanticScopes ?? []).Select(s =>
            Strings.Semantic_Scope.With(s.Name, s.Candidates, s.Methods, s.Skipped is { } reason ? Strings.Semantic_Skipped.With(reason) : Strings.Semantic_Checked)));
        if (result.T4Diag is { } d)
            lines.Add(Strings.Semantic_Counters.With(d.PairsConsidered, d.Accepted, d.NoPartner, d.BelowCosCandidate, d.GateCos, d.GateStructOrApi,
                d.GateMinStruct, d.ApiDisjoint, d.BehaviorDivergent, d.NoVector));
        return lines;
    }

    /// <summary>The price of uniting the copies: what the similarity scores do not say.</summary>
    public static string? Cost(CloneFamily f) => f.Cost is not { } c ? null :
        Strings.Cost_Text.With(c.SharedTokens, c.Effects, c.Dependencies.Count, c.Scope switch
        {
            RefactorScope.SameType => Strings.Scope_SameType,
            RefactorScope.SameProject => Strings.Scope_SameProject,
            RefactorScope.CommonDependency => Strings.Scope_CommonDependency,
            RefactorScope.LinkedSource => Strings.Scope_LinkedSource,
            _ => Strings.Scope_NewDependency,
        });

    /// <summary>What to do, why, which statements to move and what has to stay different.</summary>
    public static string? Advice(CloneFamily f)
    {
        if (f.Advice is not { } a || (!Baseline.IsLogical(f) && !NearCopy.IsRaised(f) && a.Fragment is null)) return null;
        string action = a.Action switch
        {
            RefactoringAction.ExtractMethod => Strings.Action_ExtractMethod,
            RefactoringAction.ExtractFragment => Strings.Action_ExtractFragment,
            RefactoringAction.Parameterize => Strings.Action_Parameterize,
            RefactoringAction.ShareTestSetup => Strings.Action_ShareTestSetup,
            RefactoringAction.ShareType => Strings.Action_ShareType,
            RefactoringAction.CallProductionCode => Strings.Action_CallProductionCode,
            _ => Strings.Action_KeepSeparate,
        };
        return Strings.Advice_Text.With(action, a.Reason) +
            (a.Fragment is { WholeBody: false } fragment && a.Action != RefactoringAction.KeepSeparate ? " " + Strings.Advice_Move.With(Fragment(fragment)) : "") +
            (a.Keep.Count > 0 ? " " + Strings.Advice_Keep.With(string.Join("; ", a.Keep)) : "");
    }

    public static string Fragment(CommonFragment f) =>
        Strings.Fragment_Lines.With(f.Lines.StartLineA, f.Lines.EndLineA, f.Lines.StartLineB, f.Lines.EndLineB, f.Lines.TokensMatched, Returns(f));

    private static string Returns(CommonFragment f) =>
        f.Outputs switch { 0 => "", 1 => Strings.Fragment_OneResult, _ => Strings.Fragment_Results.With(f.Outputs) };

    /// <summary>What the topic is about, or null for a single finding.</summary>
    public static string? Topic(IReadOnlyList<CloneFamily> topic)
    {
        if (topic.Count < 2) return null;
        var types = Topics.Types(topic);
        return Strings.Topic_Text.With(topic.Count, string.Join(", ", types.Take(4)) + (types.Count > 4 ? "…" : ""));
    }

    /// <summary>What near copies are and how many there are, or null when there are none.</summary>
    public static string? NearCopies(IReadOnlyList<NearCopyGroup> groups) => groups.Count == 0 ? null
        : Strings.Near_About.With(groups.Count, groups.Sum(g => g.Members.Count), groups.Count(g => g.IsTest));

    /// <summary>Methods of the group and what differs in its best pair.</summary>
    public static string NearGroup(NearCopyGroup g) =>
        string.Join(" ↔ ", g.Members.Take(4).Select(m => $"{m.Info.OwnerType.Split('.')[^1]}.{m.Info.Name} {PathUtil.Shorten(m.Info.FilePath)}:{m.Info.StartLine}")) +
        (g.Members.Count > 4 ? $" … +{g.Members.Count - 4}" : "") +
        (g.Pairs[0].Advice is { Keep.Count: > 0 } advice ? Strings.Near_Differences.With(advice.Naming ?? advice.Keep[^1]) : "");

    /// <summary>Near copies listed in text and console reports; the rest is one option away.</summary>
    public const int MaxNearCopies = 20;

    /// <summary>What copies with extra code are and how many there are, or null when there are none.</summary>
    public static string? ExtendedCopies(IReadOnlyList<ExtendedCopy>? copies) => copies is not { Count: > 0 } ? null
        : Strings.Copies_About.With(copies.Count, copies.Sum(c => c.Members.Count));

    /// <summary>Methods of the group with their sizes and what the closest pair shares.</summary>
    public static string ExtendedCopy(ExtendedCopy c) =>
        string.Join(" ↔ ", c.Members.Take(4).Select(m => $"{m.Info.OwnerType.Split('.')[^1]}.{m.Info.Name} {PathUtil.Shorten(m.Info.FilePath)}:{m.Info.StartLine} ({Strings.Tokens.With(m.Tokens.Length)})")) +
        (c.Members.Count > 4 ? $" … +{c.Members.Count - 4}" : "") + ". " + ExtendedCopySize(c);

    public static string ExtendedCopySize(ExtendedCopy c) =>
        CommonCode(c.Members.Count, c.Pairs[0].Common);

    /// <summary>With more than two methods only the largest pair is measured.</summary>
    private static string CommonCode(int members, int tokens, string returns = "") =>
        (members > 2 ? Strings.Common_CodeUpTo : Strings.Common_Code).With(tokens, returns);

    /// <summary>Copies with extra code listed in text and console reports; the rest is one option away.</summary>
    public const int MaxExtendedCopies = 20;

    /// <summary>What shared fragments are and how many there are, or null when there are none.</summary>
    public static string? Fragments(SharedFragments? f) => f is null or { Listed.Count: 0, Others: 0 } ? null
        : Strings.Fragments_About.With(f.Listed.Count, f.Listed.SelectMany(x => x.Places).DistinctBy(p => p.Unit.Info).Count()) +
          (f.Others > 0 ? " " + Strings.Fragments_Others.With(f.Others) : "");

    /// <summary>Methods with the lines of the shared step in each, and what it takes to move it.</summary>
    public static string SharedFragment(SharedFragment f)
    {
        static string Class(FragmentPlace p) => p.Unit.Info.OwnerType.Split('.')[^1];
        bool oneClass = FragmentOwners(f).Count == 1;
        return (oneClass ? Class(f.Places[0]) + ": " : "") +
            string.Join(" ↔ ", f.Places.Take(4).Select(p => $"{(oneClass ? "" : Class(p) + ".")}{p.Unit.Info.Name} {PathUtil.Shorten(p.Unit.Info.FilePath)}:{p.StartLine}–{p.EndLine}")) +
            (f.Places.Count > 4 ? $" … +{f.Places.Count - 4}" : "") + ". " + FragmentSize(f);
    }

    /// <summary>Classes the step occurs in. One name in two projects is two classes.</summary>
    public static IReadOnlyList<string> FragmentOwners(SharedFragment f) =>
        f.Places.Select(p => p.Unit.Info).DistinctBy(m => (m.OwnerType, m.ProjectName)).Select(m => m.OwnerType).ToList();

    /// <summary>Projects are named when the step needs a home both can use.</summary>
    public static string FragmentSize(SharedFragment f)
    {
        var projects = f.Places.Select(p => p.Unit.Info.ProjectName).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        return CommonCode(f.Places.Count, f.Largest.Lines.TokensMatched, Returns(f.Largest)) +
            (projects.Count > 1 ? " " + Strings.Fragments_Projects.With(string.Join(", ", projects.Take(4)), projects.Count > 4 ? Strings.Fragments_MoreProjects.With(projects.Count - 4) : "") : "");
    }

    /// <summary>Shared fragments listed in text and console reports; the rest is one option away.</summary>
    public const int MaxFragments = 20;

    public static string Informational(InformationalGroup g) =>
        Strings.Informational_Group.With(CloneKindLabels.Of(g.Kind), g.Families.Count, g.Methods, g.Reason) +
        (g.WithFragment.Count > 0 ? " " + Strings.Informational_Fragments.With(g.WithFragment.Count) : "");

    public static string Review(ReviewLevel level) => level switch
    {
        ReviewLevel.Extract => Strings.Review_Extract,
        ReviewLevel.Inspect => Strings.Review_Inspect,
        _ => Strings.Review_Informational,
    };

    /// <summary>What happened to the family since the baseline, or empty without one.</summary>
    public static string Change(FamilyChange change) => change switch
    {
        FamilyChange.New => Strings.Change_New,
        FamilyChange.Expanded => Strings.Change_Expanded,
        FamilyChange.Reduced => Strings.Change_Reduced,
        FamilyChange.Existing => Strings.Change_Existing,
        _ => "",
    };
}
