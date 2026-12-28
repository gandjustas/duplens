using System.Text.RegularExpressions;

namespace DupLens.Core;

/// <summary>How far the copies are from each other: decides what a shared implementation has to cross.</summary>
public enum RefactorScope { SameType, SameProject, CommonDependency, LinkedSource, NewDependency }

/// <summary>What it takes to unite the copies. Computed separately from similarity: identical code can still
/// be expensive to share, and the similarity scores say nothing about that.</summary>
/// <param name="SharedTokens">Size of the largest common fragment; the whole method for exact copies.</param>
/// <param name="Effects">Statements that change state outside the method.</param>
/// <param name="Dependencies">Called operations outside the .NET platform, whose contracts the shared code inherits.</param>
public sealed record RefactoringCost(int SharedTokens, int Effects, IReadOnlyList<string> Dependencies, RefactorScope Scope)
{
    /// <summary>From here on the called contracts, not the text, decide whether the copies may be united.</summary>
    public const int ManyDependencies = 2;

    /// <summary>A new project reference has to pay for itself with more code than a helper in place.</summary>
    public const int NewDependencyMinTokens = 100;

    public static RefactoringCost Of(CloneFamily f)
    {
        var core = f.CoreMembers;
        bool exact = f.Kind is CloneKind.ExactT1 or CloneKind.RenamedT2 or CloneKind.ParametricT2P;
        int smallest = core.Min(m => m.Info.TokenCount);
        int shared = exact ? smallest : Math.Min(smallest, f.Fragments?.Select(x => x.TokensMatched).DefaultIfEmpty(0).Max() ?? 0);
        return new RefactoringCost(shared,
            core.Max(m => m.Behavior.IsDefaultOrEmpty ? 0 : m.Behavior.Sum(s => EffectRegex.Count(s))),
            core.SelectMany(Calls).Distinct(StringComparer.Ordinal).Where(id => !IsPlatform(id)).Order(StringComparer.Ordinal).ToList(),
            f.Scope ?? RefactorScope.SameProject);
    }

    /// <summary>The copied code alone does not pay for a new project reference.</summary>
    internal bool TooShortForNewDependency => Scope == RefactorScope.NewDependency && SharedTokens < NewDependencyMinTokens;

    /// <summary>Size of the type when the core members are the same methods of its copies, otherwise null. The price of
    /// sharing is paid once for the whole type, so a short method says little about it.</summary>
    internal static int? CopiedType(CloneFamily f)
    {
        var core = f.CoreMembers;
        int tokens = core[0].OwnerTokens;
        return tokens >= NewDependencyMinTokens && core.All(m => m.OwnerHash == core[0].OwnerHash && m.Info.Name == core[0].Info.Name)
            && core.Select(m => m.Info.FilePath).Distinct(StringComparer.Ordinal).Skip(1).Any() ? tokens : null; // a linked file is not a copy
    }

    /// <summary>The reason not to recommend uniting even identical copies without a look, or null.</summary>
    public string? Objection()
    {
        if (TooShortForNewDependency)
            return Strings.Cost_NoDependency;
        if (Dependencies.Count >= ManyDependencies)
            return Strings.Cost_ManyOperations.With(Dependencies.Count, Names(Dependencies));
        return null;
    }

    public static IEnumerable<string> Calls(ExtractedUnit u) => u.Refs.IsDefaultOrEmpty ? [] :
        u.Refs.Where(r => r.Kind == EdgeKind.Calls).Select(r => r.CalleeDocId);

    /// <summary>"M:Ns.Type.Method``1(System.Int32)~System.Int32" → "Type.Method".</summary>
    public static string ShortName(string docId)
    {
        string path = docId.Split('(', '~')[0];
        var parts = path[(path.IndexOf(':', StringComparison.Ordinal) + 1)..].Split('.');
        return string.Join('.', parts.TakeLast(2).Select(p => p.Split('`')[0]));
    }

    private static string Names(IReadOnlyList<string> ids) =>
        string.Join(", ", ids.Take(3).Select(ShortName)) + (ids.Count > 3 ? "…" : "");

    private static bool IsPlatform(string docId) =>
        docId.StartsWith("M:System.", StringComparison.Ordinal) || docId.StartsWith("M:Microsoft.", StringComparison.Ordinal);

    // Behavior summaries: a call statement whose result is dropped, or a write to a field or property.
    private static readonly Regex EffectRegex = new(@"S\|(?:Await )?Call:|(?<=^|[ |{])[FE] Assign|(?:Inc|Dec) [FE]\b",
        RegexOptions.Compiled | RegexOptions.CultureInvariant, TimeSpan.FromSeconds(5));
}
