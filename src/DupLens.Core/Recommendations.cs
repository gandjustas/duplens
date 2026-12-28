namespace DupLens.Core;

public enum ReviewLevel { Extract, Inspect, Informational }

public static class Recommendations
{
    public static IReadOnlyList<CloneFamily> Rank(IEnumerable<CloneFamily> families, ExtractSize? size = null) =>
        Topics.Order(families.Select(f => Assess(f, size ?? ExtractSize.Default)).Select(f => f with { Advice = RefactoringAdvice.Of(f) }).ToList());

    private static CloneFamily Assess(CloneFamily f, ExtractSize size)
    {
        if (!Baseline.IsLogical(f))
            return f.Kind == CloneKind.BehaviorDivergent && !f.IsMixed && NearCopy.Is(f.Members[0], f.Members[1])
                ? f with
                {
                    Review = ReviewLevel.Inspect,
                    Hint = Strings.Hint_NearCopy,
                }
                : f with { Review = ReviewLevel.Informational };
        f = f with { Cost = RefactoringCost.Of(f) };
        if (f.IsMixed)
            return f with { Review = ReviewLevel.Informational, Hint = Strings.Hint_Mixed };
        if (f.IsTest)
            return f with { Review = ReviewLevel.Inspect, Hint = Strings.Hint_Test };

        var subgroups = ExactSubgroupsOf(f.Members, size);
        f = f with { ExactSubgroups = subgroups.Count > 0 ? subgroups : null };

        // The verdict assesses the pairwise-confirmed core; satellites stay listed but do not dilute it.
        var core = f.CoreMembers;
        var difference = CallDifference(core);
        if (difference is not null)
            return f with { Review = ReviewLevel.Inspect, Priority = Math.Round(f.Priority * 0.5, 1), Hint = difference + PartsNote(f) };

        var first = core[0];
        if (f.Kind is CloneKind.ExactT1 or CloneKind.RenamedT2 &&
            core.All(m => m.ShapeHash == first.ShapeHash && m.ContentSig == first.ContentSig && size.Fits(m)))
            return f.Cost.Objection() is { } objection
                ? f with { Review = ReviewLevel.Inspect, Hint = (f.Cost.TooShortForNewDependency && RefactoringCost.CopiedType(f) is { } tokens
                    ? Strings.Hint_CopiedType.With(tokens)
                    : objection) + PartsNote(f, subgroups: false) }
                : f with { Review = ReviewLevel.Extract, Hint = Strings.Hint_Extract + PartsNote(f, subgroups: false) };

        string hint = f.Kind switch
        {
            CloneKind.SemanticT4 => Strings.Hint_Semantic,
            CloneKind.ParametricT2P => Strings.Hint_Parametric,
            CloneKind.GappedT3 => Strings.Hint_Gapped,
            _ => Strings.Hint_Small
        };
        return f with { Review = ReviewLevel.Inspect, Hint = hint + PartsNote(f) };
    }

    /// <summary>Which part of the family the verdict is about.</summary>
    private static string PartsNote(CloneFamily f, bool subgroups = true)
    {
        if (f.CopySets() is { Count: > 1 } sets)
            return " " + Strings.Note_CopySets.With(sets.Count, f.CoreMembers.Count);
        return (subgroups ? SubgroupNote(f) : "") + (f.Satellites is { Count: > 0 } satellites
            ? " " + Strings.Note_Satellites.With(MemberLabels.List(satellites, f.Members)) : "");
    }

    /// <summary>Pairwise-identical classes (shape+content+calls) of extractable size, ≥2 members.
    /// Independent of the family Kind: a T3/T4 family may hide exact copies.</summary>
    private static List<ExactSubgroup> ExactSubgroupsOf(IReadOnlyList<ExtractedUnit> members, ExtractSize size) =>
        members.GroupBy(m => (m.ShapeHash, m.ContentSig, CallsKey(m)))
            .Where(g => g.Count() >= 2 && g.All(size.Fits))
            .Select(g => new ExactSubgroup(g.Select(m => MemberId.Of(m)).ToList()))
            .ToList();

    internal static string CallsKey(ExtractedUnit u) => u.Refs.IsDefaultOrEmpty ? "" :
        string.Join("|", u.Refs.Where(r => r.Kind == EdgeKind.Calls)
            .Select(r => r.CalleeDocId).OrderBy(x => x, StringComparer.Ordinal));

    private static string SubgroupNote(CloneFamily f)
    {
        if (f.ExactSubgroups is not { Count: > 0 } subgroups) return "";
        return " " + Strings.Note_ExactInside.With(MemberLabels.List(subgroups.SelectMany(s => s.Members).ToList(), f.Members));
    }

    private static string? CallDifference(IReadOnlyList<ExtractedUnit> members)
    {
        static HashSet<string> Calls(ExtractedUnit u) => u.Refs.IsDefaultOrEmpty ? new(StringComparer.Ordinal) :
            u.Refs.Where(r => r.Kind == EdgeKind.Calls).Select(r => r.CalleeDocId).ToHashSet(StringComparer.Ordinal);
        static string Label(string id) => id.Split('(', '~')[0].Split('.').Last();

        var first = Calls(members[0]);
        foreach (var member in members.Skip(1))
        {
            var other = Calls(member);
            if (first.SetEquals(other)) continue;
            string left = first.Except(other, StringComparer.Ordinal).Select(Label).FirstOrDefault() ?? "—";
            string right = other.Except(first, StringComparer.Ordinal).Select(Label).FirstOrDefault() ?? "—";
            return Strings.Hint_CallsDiffer.With(left, right);
        }
        return null;
    }
}
