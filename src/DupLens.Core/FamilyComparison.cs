using static DupLens.Core.BaselineReport;

namespace DupLens.Core;

public enum FamilyChange { Uncompared, Existing, New, Expanded, Reduced }

/// <summary>Compare members of logical families, independently of source lines and ordering.
/// Exact subgroups are compared by composition (rename-aware): a subgroup blocks when it contains
/// at least one exact pair absent from the baseline's exact subgroups — even if the family itself
/// is Existing (a weak pair became exact, or an exact subgroup grew).</summary>
public static class FamilyComparison
{
    public static IReadOnlyList<CloneFamily> Compare(string path, IReadOnlyList<CloneFamily> current) => Compare(BaselineReport.Load(path), current);

    /// <summary>Without a baseline every exact copy is new.</summary>
    public static IReadOnlyList<CloneFamily> WithoutBaseline(IReadOnlyList<CloneFamily> current) =>
        [.. current.Select(f => Baseline.IsLogical(f) && f.ExactSubgroups is { } sets ? f with { ExactSubgroups = [.. sets.Select(s => s with { Blocks = true })] } : f)];

    /// <summary>Known groups that have no method in any group now: the copies are gone and could return unnoticed.</summary>
    public static int Gone(KnownFamilies known, IReadOnlyList<CloneFamily> current)
    {
        var now = current.Where(Baseline.IsLogical).SelectMany(f => f.Members).Select(m => (m.Info.ProjectName, m.Info.SymbolKey)).ToHashSet();
        return known.Families.Count(f => !f.Members.Any(m => now.Contains((m.Project, m.Symbol))));
    }

    public static IReadOnlyList<CloneFamily> Compare(KnownFamilies known, IReadOnlyList<CloneFamily> current)
    {
        var bySymbol = new Dictionary<(string, string), List<Family>>();
        foreach (var old in known.Families)
            foreach (var m in old.Members)
            {
                if (!bySymbol.TryGetValue((m.Project, m.Symbol), out var list)) bySymbol[(m.Project, m.Symbol)] = list = [];
                list.Add(old);
            }

        return current.Select(f =>
        {
            if (!Baseline.IsLogical(f)) return f;
            var members = f.Members.Select(m => new Member(m.Info.ProjectName, m.Info.SymbolKey, m.ShapeHash.ToHex(),
                m.ContentSig.ToHex(), "", m.Info.TokenCount, m.Info.StatementCount, m.IsFrameworkTemplate)).ToList();
            // Several semantic and syntactic families can share a symbol. Prefer the largest overlap.
            var previous = members.SelectMany(m => bySymbol.GetValueOrDefault((m.Project, m.Symbol)) ?? [])
                .GroupBy(old => old).OrderByDescending(g => g.Count()).ThenBy(g => g.Key.Members.Count)
                .Select(g => g.Key).FirstOrDefault();
            var remaining = previous?.Members.ToList() ?? [];
            var oldOf = new Member?[members.Count];
            for (int i = 0; i < members.Count; i++)
            {
                int index = remaining.FindIndex(old => old.Project == members[i].Project && old.Symbol == members[i].Symbol);
                if (index < 0) continue;
                oldOf[i] = remaining[index];
                remaining.RemoveAt(index);
            }

            // Match renames one-to-one only within an anchored family. A third identical copy
            // cannot consume an old slot already claimed by an unchanged member.
            for (int i = 0; i < members.Count; i++)
            {
                if (oldOf[i] is not null) continue;
                int index = remaining.FindIndex(old => old.Project == members[i].Project && old.Shape == members[i].Shape);
                if (index < 0) continue;
                oldOf[i] = remaining[index];
                remaining.RemoveAt(index);
            }

            // Merged families: members may come from OTHER baseline families (review-48a3ede
            // merge case). Resolve their identities too, and check pair novelty against ALL
            // overlapping baseline families — not just the anchored one.
            var overlapping = members.SelectMany(m => bySymbol.GetValueOrDefault((m.Project, m.Symbol)) ?? [])
                .Distinct().ToList();
            for (int i = 0; i < members.Count; i++)
            {
                if (oldOf[i] is not null) continue;
                oldOf[i] = bySymbol.GetValueOrDefault((members[i].Project, members[i].Symbol))?
                    .SelectMany(old => old.Members)
                    .FirstOrDefault(old => old.Project == members[i].Project && old.Symbol == members[i].Symbol);
            }
            var added = members.Where((_, i) => oldOf[i] is null).ToList();

            var change = previous is null || added.Count == members.Count - 1 ? FamilyChange.New
                : added.Count > 0 ? FamilyChange.Expanded
                : remaining.Count > 0 ? FamilyChange.Reduced : FamilyChange.Existing;
            var subgroups = f.ExactSubgroups?.Select(s => s with { Blocks = HasNewPair(s, members, oldOf, overlapping) }).ToList();
            return f with
            {
                Change = change,
                IsNew = change is FamilyChange.New or FamilyChange.Expanded,
                AddedMembers = added.Select(m => MemberId.Of(m.Project, m.Symbol)).ToList(),
                ExactSubgroups = subgroups
            };
        }).ToList();
    }

    /// <summary>A subgroup blocks when any of its exact pairs is absent from EVERY overlapping
    /// baseline family's subgroups. Unmatched (new) members form new pairs with everyone; a fully
    /// covered subgroup does not block, so body edits preserving equivalence, one-to-one renames
    /// and merges of known pairs stay quiet.</summary>
    private static bool HasNewPair(ExactSubgroup subgroup, List<Member> members, Member?[] oldOf, List<Family> overlapping)
    {
        if (overlapping.Count == 0) return true;
        var olds = subgroup.Members.Select(str =>
        {
            int index = members.FindIndex(m => MemberId.Of(m.Project, m.Symbol) == str);
            return index >= 0 ? oldOf[index] : null;
        }).ToList();
        for (int a = 0; a < olds.Count; a++)
            for (int b = a + 1; b < olds.Count; b++)
            {
                if (olds[a] is null || olds[b] is null) return true;
                var ka = (olds[a]!.Project, olds[a]!.Symbol);
                var kb = (olds[b]!.Project, olds[b]!.Symbol);
                if (!overlapping.Any(old => old.Subgroups.Any(set => set.Contains(ka) && set.Contains(kb)))) return true;
            }
        return false;
    }
}
