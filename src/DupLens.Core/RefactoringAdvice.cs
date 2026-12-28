using System.Text.Json.Serialization;

namespace DupLens.Core;

public enum RefactoringAction { ExtractMethod, ExtractFragment, Parameterize, ShareTestSetup, KeepSeparate, ShareType, CallProductionCode }

/// <summary>What to do with a family, why, and which differences the change has to preserve.</summary>
/// <param name="Keep">Concrete differences between the copies that must survive the refactoring.</param>
/// <param name="Fragment">Statements to move, for the pair (EvidencePair or the first two core members).</param>
public sealed record RefactoringAdvice(
    RefactoringAction Action, string Reason, IReadOnlyList<string> Keep, CommonFragment? Fragment = null)
{
    /// <summary>The difference in names or calls among <see cref="Keep"/>.</summary>
    [JsonIgnore]
    public string? Naming { get; init; }

    /// <summary>More variables to hand back than one makes an extracted fragment harder to read than the copy.</summary>
    private const int MaxOutputs = 1;

    /// <summary>More differing names than this mean a different algorithm, not a parameter.</summary>
    private const int MaxParameters = 3;

    public static RefactoringAdvice Of(CloneFamily f)
    {
        if (f.Kind is not CloneKind.BehaviorDivergent && !Baseline.IsLogical(f))
            return new(RefactoringAction.KeepSeparate, InformationalSummary.Reason(f.Kind), []);
        if (f.IsMixed)
            return f.Kind != CloneKind.BehaviorDivergent && TestsCopyProduction(f)
                ? new(RefactoringAction.CallProductionCode, Strings.Advice_TestsCopyProduction, [])
                : new(RefactoringAction.KeepSeparate, Strings.Advice_TestIndependent, []);
        // The strongest pair can be exact while the core as a whole differs in literals.
        var advice = f.Kind is CloneKind.ExactT1 or CloneKind.RenamedT2 && f.CoreIsSame ? ForExact(f) : ForSimilar(f);
        return advice.Action == RefactoringAction.KeepSeparate && f.Kind != CloneKind.BehaviorDivergent && RefactoringCost.CopiedType(f) is { } size
            ? advice with { Action = RefactoringAction.ShareType, Reason = Strings.Advice_CopiedType.With(size) }
            : advice;
    }

    /// <summary>Every test method of the core repeats a production method under the same name. A checker written
    /// independently has its own name, and a fake repeats only a few short lines of the class it replaces.</summary>
    private static bool TestsCopyProduction(CloneFamily f)
    {
        var core = f.CoreMembers.ToLookup(m => m.Info.IsTest);
        return core[true].Any() && core[true].All(test => core[false].Any(code => code.Info.Name == test.Info.Name
            && code.Info.FilePath != test.Info.FilePath // one file linked into two projects is not a copy
            && (code.RawTokenHash == test.RawTokenHash || (code.ShapeHash == test.ShapeHash && code.ContentSig == test.ContentSig))
            && (test.Info.TokenCount >= CommonFragment.MinTokens || TypeName(code) == TypeName(test))));

        static string TypeName(ExtractedUnit u) => u.Info.OwnerType.Split('.')[^1];
    }

    private static RefactoringAdvice ForExact(CloneFamily f) =>
        f.IsTest ? new(RefactoringAction.ShareTestSetup, Strings.Advice_TestCodeSame, [Strings.Keep_ExpectedResult])
        : f.Cost is { TooShortForNewDependency: true }
            ? new(RefactoringAction.KeepSeparate, Strings.Advice_DependencyCostly, [])
            : new(RefactoringAction.ExtractMethod, f.HasWeakerMembers ? Strings.Advice_CoreSame : Strings.Advice_CodeSame, []);

    private static RefactoringAdvice ForSimilar(CloneFamily f)
    {
        var core = f.CoreMembers;
        var (a, b) = Pair(f, core);
        var (calls, counterparts) = CallDifferences(core);
        var names = NameDifferences(a, b);
        bool divergent = f.Kind == CloneKind.BehaviorDivergent;
        bool literals = f.Kind is CloneKind.ParametricT2P or CloneKind.ExactT1 or CloneKind.RenamedT2;

        var keep = new List<string>();
        if (literals) keep.Add(Strings.Keep_Literals);
        string? naming = null; // says more in one line than the canonical text of a changed effect
        if (names is { Count: > 0 }) keep.Add(naming = Strings.Keep_Names.With(List(names)));
        else if (calls.Count > 0) keep.Add(naming = Strings.Keep_Calls.With(List(calls)));
        if (counterparts.Count > 0)
        {
            keep.Add(Strings.Keep_Counterparts.With(List(counterparts)));
            naming ??= keep[^1];
        }
        if (divergent && BehaviorDiff.Classify(a.Behavior, b.Behavior, out string behavior) == BehaviorCompat.Different) keep.Add(behavior);

        var fragment = CommonFragment.Find(a, b);
        if (fragment is { Outputs: > MaxOutputs }) fragment = null;
        // Same tokens around at most a few names: the names can become parameters.
        bool parameters = !divergent && names is { Count: <= MaxParameters };

        return Choose() with { Naming = naming };

        RefactoringAdvice Choose()
        {
            if (f.IsTest)
                return fragment is not null || parameters || NearCopy.IsRaised(f)
                    ? new(RefactoringAction.ShareTestSetup, fragment is not null && !parameters
                            ? Strings.Advice_StatementsInRow.With(fragment.Statements) : Strings.Advice_TestDataDiffers,
                        [Strings.Keep_TestData, .. keep], fragment)
                    : new(RefactoringAction.KeepSeparate, Strings.Advice_TestSkeleton, keep);
            if (!divergent && core.Min(m => m.Info.TokenCount) < CommonFragment.MinTokens)
                return new(RefactoringAction.KeepSeparate, Strings.Advice_TooShort.With(CommonFragment.MinTokens), keep);
            if (parameters)
                return names!.Count == 0 && !literals
                    ? new(RefactoringAction.ExtractMethod, counterparts.Count > 0
                        ? Strings.Advice_OwnOperations : Strings.Advice_TypesOrLiterals, keep, fragment)
                    : new(RefactoringAction.Parameterize, names.Count == 0 ? Strings.Advice_OnlyLiterals : Strings.Advice_FewNames, keep, fragment);
            if (fragment is not null)
                return new(RefactoringAction.ExtractFragment, Strings.Advice_FragmentInside.With(fragment.Statements), keep, fragment);
            if (NearCopy.IsRaised(f))
                return new(RefactoringAction.Parameterize, Strings.Advice_AlmostSame, keep);
            if (!divergent && calls.Count == 0)
                return new(RefactoringAction.ExtractMethod, Strings.Advice_SameOperations, [Strings.Keep_Checks, .. keep]);
            return new(RefactoringAction.KeepSeparate, Strings.Advice_OnlySkeleton, keep);
        }
    }

    private static string List(List<string> items) => string.Join(", ", items.Take(4)) + (items.Count > 4 ? "…" : "");

    private static (ExtractedUnit A, ExtractedUnit B) Pair(CloneFamily f, IReadOnlyList<ExtractedUnit> core)
    {
        ExtractedUnit? ById(string? id) => id is null ? null : core.FirstOrDefault(m => MemberId.Of(m) == id);
        return ById(f.EvidencePair?.A) is { } a && ById(f.EvidencePair?.B) is { } b ? (a, b) : (core[0], core[^1]);
    }

    /// <summary>Names that differ at the same positions, or null when the token streams do not line up.</summary>
    private static List<string>? NameDifferences(ExtractedUnit a, ExtractedUnit b)
    {
        if (a.Tokens.IsDefaultOrEmpty || b.Tokens.IsDefaultOrEmpty || a.Tokens.Length != b.Tokens.Length) return null;
        var names = new List<string>();
        for (int i = 0; i < a.Tokens.Length; i++)
        {
            var (ta, tb) = (a.Tokens[i], b.Tokens[i]);
            if (ta.Text == tb.Text) continue;
            if (ta.Kind != tb.Kind || ta.Text.StartsWith('$') || tb.Text.StartsWith('$')) return null;
            string difference = $"{ta.Text} / {tb.Text}";
            if (!names.Contains(difference, StringComparer.Ordinal)) names.Add(difference);
        }
        return names;
    }

    /// <summary>Calls that some core members make and others do not. Counterparts are calls with the same type
    /// and method name on every side: each copy of the code uses its own copy of the operation.</summary>
    private static (List<string> Different, List<string> Counterparts) CallDifferences(IReadOnlyList<ExtractedUnit> core)
    {
        var sets = core.Select(m => RefactoringCost.Calls(m).ToHashSet(StringComparer.Ordinal)).ToList();
        var shortNames = sets.Select(s => s.Select(RefactoringCost.ShortName).ToHashSet(StringComparer.Ordinal)).ToList();
        var differing = sets.SelectMany(s => s).Distinct(StringComparer.Ordinal).Where(id => !sets.All(s => s.Contains(id)))
            .Select(RefactoringCost.ShortName).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToList();
        return (differing.Where(n => !shortNames.All(s => s.Contains(n))).ToList(),
            differing.Where(n => shortNames.All(s => s.Contains(n))).ToList());
    }
}
