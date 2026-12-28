using System.Collections.Immutable;
using DupLens.Core;

namespace DupLens.Reporting;

/// <summary>JSON report, schema 2: every method is described once in "units", families and edges refer to it
/// by index. Projections are lazy, so the serializer streams them without building the whole report.</summary>
internal static class CompactReport
{
    public static object Of(ScanResult result, bool details)
    {
        var units = new List<ExtractedUnit>();
        var indexOf = new Dictionary<UnitInfo, int>();
        foreach (var unit in result.Families.SelectMany(f => f.Members).Concat((result.Fragments?.Listed ?? []).SelectMany(f => f.Places).Select(p => p.Unit))
                     .Concat((result.ExtendedCopies ?? []).SelectMany(c => c.Members)))
            if (indexOf.TryAdd(unit.Info, units.Count)) units.Add(unit);

        return new
        {
            result.UnitsAnalyzed, result.FilesAnalyzed, result.ProjectsAnalyzed, result.Elapsed, result.FromCache, result.LoaderUsed,
            result.Warnings, result.LoadDiagnostics, loadIssues = result.LoadIssues?.Select(i => new { i.Kind, i.Message, i.Project }), result.Projects, result.GitRevision, result.GitDirty,
            result.SemanticStatus, result.SemanticWarning, result.SemanticScopes, result.T4Diag, result.FailOn,
            informational = InformationalSummary.Of(result.Families).Select(g => new { g.Kind, g.Reason, families = g.Families.Count, g.Methods, withFragment = g.WithFragment.Count }),
            nearCopies = NearCopy.Groups(result.Families).Select(g => new { members = g.Members.Select(m => indexOf[m.Info]), pairs = g.Pairs.Count, g.IsTest }),
            extendedCopies = result.ExtendedCopies?.Select(c => new
            {
                members = c.Members.Select(m => indexOf[m.Info]),
                pairs = c.Pairs.Select(p => new { shorter = indexOf[p.Shorter.Info], longer = indexOf[p.Longer.Info], commonTokens = p.Common }),
            }),
            sharedFragments = result.Fragments is not { } s ? null : new
            {
                listed = s.Listed.Select(f => new
                {
                    places = f.Places.Select(p => new { member = indexOf[p.Unit.Info], p.StartLine, p.EndLine }),
                    tokens = f.Largest.Lines.TokensMatched, f.Largest.Statements, f.Largest.Outputs,
                }),
                s.Others,
            },
            units = units.Select(u => Unit(u, details)),
            families = result.Families.Select(f => Family(f, indexOf)),
        };
    }

    private static object Unit(ExtractedUnit u, bool details) => new
    {
        u.Info,
        u.ShapeHash,
        u.ContentSig,
        CallsHash = BaselineReport.CallsHash(u),
        IsFrameworkTemplate = u.IsFrameworkTemplate ? true : (bool?)null,
        details = !details ? null : new
        {
            u.RawTokenHash, u.ShapeHashP, u.CanonicalHash, u.BehaviorSig,
            tokens = OrNull(u.Tokens), subtreeBag = OrNull(u.SubtreeBag), fps = OrNull(u.Fps), apiSet = OrNull(u.ApiSet),
            refs = OrNull(u.Refs), behavior = OrNull(u.Behavior),
            canonicalText = u.CanonicalText.Length > 0 ? u.CanonicalText : null,
        },
    };

    private static object Family(CloneFamily f, Dictionary<UnitInfo, int> indexOf)
    {
        // Member ids can repeat within a family (one symbol in two builds of a project); like the readers, take the first.
        var byId = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var m in f.Members) byId.TryAdd(MemberId.Of(m), indexOf[m.Info]);
        int[]? Refs(IReadOnlyList<string>? ids) => ids?.Select(id => byId[id]).ToArray();

        return new
        {
            f.Kind, f.Review, f.Priority, f.Topic, f.Hint, f.RefactorLocation, f.Cost, f.Advice, f.FanIn, f.IsTest, f.IsMixed,
            f.FamilyFingerprint, f.Change, f.IsNew, f.BlocksNewCode,
            members = f.Members.Select(m => indexOf[m.Info]),
            satellites = Refs(f.Satellites),
            addedMembers = Refs(f.AddedMembers),
            exactSubgroups = f.ExactSubgroups?.Select(s => new { members = Refs(s.Members), s.Blocks }),
            copySets = Baseline.IsLogical(f) && f.CopySets() is { Count: > 0 } sets ? sets.Select(s => new { members = s.Members.Select(m => indexOf[m.Info]), s.LiteralsDiffer }) : null,
            evidence = Rounded(f.Evidence),
            evidencePair = f.EvidencePair is { } p ? new[] { byId[p.A], byId[p.B] } : null,
            f.Fragments,
            edges = f.Edges?.Select(e => new { a = byId[e.A], b = byId[e.B], e.Kind, evidence = Rounded(e.Evidence), e.Fragments }),
            f.UnverifiedPairs,
        };
    }

    private static CloneEvidence? Rounded(CloneEvidence? e) => e is null ? null : new CloneEvidence(
        Math.Round(e.Struct, 4), Math.Round(e.Token, 4), Math.Round(e.Containment, 4), Math.Round(e.ApiJaccard, 4),
        Math.Round(e.Score, 4), Math.Round(e.Cos, 4));

    private static ImmutableArray<T>? OrNull<T>(ImmutableArray<T> items) => items.IsDefaultOrEmpty ? null : items;
}
