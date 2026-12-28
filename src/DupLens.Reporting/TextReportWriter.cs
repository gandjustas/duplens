using System.Globalization;
using System.Text;
using DupLens.Core;

namespace DupLens.Reporting;

/// <summary>Human-readable text report (default): plain-language recommendations to remove duplication,
/// one block per family with the affected methods, where to extract, and how similar they are.
/// No ANSI markup — friendly for terminals, logs and piping.</summary>
public sealed class TextReportWriter : IReportWriter
{
    public string Format => "text";

    public async Task WriteAsync(ScanResult result, string? outDir, CancellationToken ct)
    {
        var sb = new StringBuilder();
        sb.AppendLine(Strings.Text_Title);
        sb.AppendLine(new string('=', 60));
        sb.AppendLine(Strings.Text_Analyzed.With(result.UnitsAnalyzed, result.FilesAnalyzed, result.ProjectsAnalyzed, result.Elapsed.TotalSeconds,
            result.FromCache ? Strings.Text_FromCache : result.LoaderUsed));
        foreach (string message in ReportMessages.Of(result))
            sb.AppendLine(Strings.Text_Warning.With(message));
        foreach (string line in ReportMessages.Semantic(result))
            sb.AppendLine(line);
        foreach (var ex in result.T4Diag?.Examples ?? [])
            sb.AppendLine("  " + Strings.Text_Example.With(ex));
        if (result.GitRevision is { } rev)
            sb.AppendLine(Strings.Text_Revision.With(rev, result.GitDirty ? Strings.Text_Dirty : ""));
        if (result.Projects is { Count: > 0 })
            sb.AppendLine(Strings.Text_Projects.With(string.Join(", ", result.Projects)));

        var logical = result.Families.Where(Baseline.IsLogical).ToList();
        var prod = logical.Where(f => !f.IsTest && !f.IsMixed).ToList();
        var mixed = logical.Where(f => f.IsMixed).ToList();
        var tests = logical.Where(f => f.IsTest).ToList();
        var informational = InformationalSummary.Of(result.Families);

        if (logical.Count == 0)
        {
            sb.AppendLine();
            sb.AppendLine(result.Families.Any(NearCopy.IsRaised) || result.Fragments is { Listed.Count: > 0 } || result.ExtendedCopies is { Count: > 0 } ? Strings.Text_NoDuplicates : Strings.Text_NothingToDo);
        }
        else
        {
            sb.AppendLine(Strings.Text_Found.With(logical.Count, prod.Count, tests.Count, mixed.Count));
            AppendSection(sb, result, Strings.Section_Main, prod);
            AppendSection(sb, result, Strings.Section_Tests, tests);
            AppendSection(sb, result, Strings.Section_Mixed, mixed);
        }

        var near = NearCopy.Groups(result.Families);
        if (ReportMessages.NearCopies(near) is { } about)
        {
            sb.AppendLine();
            sb.AppendLine(about);
            foreach (var g in near.Take(ReportMessages.MaxNearCopies))
                sb.AppendLine("  • " + ReportMessages.NearGroup(g));
            if (result.Informational == InformationalDetail.Full)
                AppendSection(sb, result, Strings.Section_NearAll, near.SelectMany(g => g.Pairs).ToList());
            else if (near.Count > ReportMessages.MaxNearCopies)
                sb.AppendLine("  " + Strings.Text_More.With(near.Count - ReportMessages.MaxNearCopies));
        }

        if (ReportMessages.ExtendedCopies(result.ExtendedCopies) is { } aboutCopies)
        {
            sb.AppendLine();
            sb.AppendLine(aboutCopies);
            int shown = result.Informational == InformationalDetail.Full ? int.MaxValue : ReportMessages.MaxExtendedCopies;
            foreach (var c in result.ExtendedCopies!.Take(shown))
                sb.AppendLine("  • " + ReportMessages.ExtendedCopy(c));
            if (result.ExtendedCopies!.Count > shown)
                sb.AppendLine("  " + Strings.Text_More.With(result.ExtendedCopies.Count - shown));
        }

        if (ReportMessages.Fragments(result.Fragments) is { } fragments)
        {
            sb.AppendLine();
            sb.AppendLine(fragments);
            int shown = result.Informational == InformationalDetail.Full ? int.MaxValue : ReportMessages.MaxFragments;
            foreach (var f in result.Fragments!.Listed.Take(shown))
                sb.AppendLine("  • " + ReportMessages.SharedFragment(f));
            if (result.Fragments.Listed.Count > shown)
                sb.AppendLine("  " + Strings.Text_More.With(result.Fragments.Listed.Count - shown));
        }

        if (informational.Count > 0)
        {
            sb.AppendLine();
            sb.AppendLine(Strings.Text_InformationalTotal.With(informational.Sum(g => g.Families.Count)));
            foreach (var g in informational)
            {
                sb.AppendLine("  • " + ReportMessages.Informational(g));
                foreach (var f in g.WithFragment.Take(MaxFragmentExamples))
                    sb.AppendLine(CultureInfo.CurrentCulture, $"      {string.Join(" ↔ ", f.Members.Select(m => $"{Short(m.Info.FilePath)} {m.Info.Name}"))}: {ReportMessages.Fragment(f.Advice!.Fragment!)}");
            }
            if (result.Informational == InformationalDetail.Full)
                foreach (var g in informational)
                    AppendSection(sb, result, Strings.Section_Informational.With(CloneKindLabels.Of(g.Kind)), g.Families);
            else
                sb.AppendLine("  " + Strings.Text_FullList);
        }

        await WriteTextAsync(sb.ToString(), outDir, ct);
    }

    internal static async Task WriteTextAsync(string text, string? outDir, CancellationToken ct)
    {
        await Console.Out.WriteAsync(text);
        if (outDir is not null)
        {
            Directory.CreateDirectory(outDir);
            string file = Path.Combine(outDir, "duplens-report.txt");
            await File.WriteAllTextAsync(file, text, new UTF8Encoding(false), ct);
            await Console.Out.WriteLineAsync(Strings.Text_File.With(Path.GetFullPath(file)));
        }
    }

    internal static void AppendSection(StringBuilder sb, ScanResult result, string title, IReadOnlyList<CloneFamily> families)
    {
        if (families.Count == 0) return;
        sb.AppendLine();
        sb.AppendLine(CultureInfo.CurrentCulture, $"── {title} ──");
        int i = 1;
        foreach (var (f, topic) in Topics.Group(families).SelectMany(t => t.Select(f => (f, t))))
        {
            // Followers of a topic are listed in short, except those that fail the build.
            if (f != topic[0] && !result.BlocksAgainstBaseline(f))
            {
                sb.AppendLine("    + " + Strings.Family_Short.With(CloneKindLabels.Of(f), f.Members.Max(m => m.Info.TokenCount), ReportMessages.Review(f.Review),
                    string.Join(" ↔ ", f.Members.Take(4).Select(m => $"{m.Info.Name} {Short(m.Info.FilePath)}:{m.Info.StartLine}")) + (f.Members.Count > 4 ? $" … +{f.Members.Count - 4}" : "")));
                continue;
            }
            sb.AppendLine();
            sb.AppendLine(CultureInfo.CurrentCulture, $"[{i++}] {Strings.Family_Title.With(CloneKindLabels.Of(f), f.Members.Count, f.Members.Max(m => m.Info.TokenCount), f.Priority, f.IsNew ? Strings.Family_New : "")}");
            if (f.Change != FamilyChange.Uncompared)
            {
                sb.AppendLine(CultureInfo.CurrentCulture, $"    CI: {ReportMessages.Change(f.Change)}{(result.BlocksAgainstBaseline(f) ? Strings.Family_Blocks : "")}");
                if (f.BlocksNewCode && f.Review != ReviewLevel.Extract &&
                    f.ExactSubgroups?.Where(s => s.Blocks).ToList() is { Count: > 0 } blocking)
                    sb.AppendLine("    " + Strings.Family_BlockingSets.With(string.Join("; ", blocking.Select(s => MemberLabels.List(s.Members, f.Members)))));
                foreach (var member in f.AddedMembers ?? [])
                    sb.AppendLine("    + " + member);
            }
            if (Baseline.IsLogical(f) && f.CopySets() is { Count: > 1 } sets)
                AppendCopySets(sb, f, sets);
            else
            {
                if (f.ExactSubgroups is { Count: > 0 } subgroups &&
                    subgroups.Sum(s => s.Members.Count) < f.Members.Count)
                    sb.AppendLine("    " + Strings.Family_ExactSubgroup.With(MemberLabels.List(subgroups.SelectMany(s => s.Members).ToList(), f.Members)));
                if (f.Satellites is { Count: > 0 } satellites)
                    sb.AppendLine("    " + Strings.Family_Satellites.With(MemberLabels.List(satellites, f.Members)));
            }
            sb.AppendLine("    " + Strings.Family_Methods);
            foreach (var m in f.Members.Take(8))
                sb.AppendLine(CultureInfo.CurrentCulture, $"      • {m.Info.OwnerType}.{m.Info.Name} — {Short(m.Info.FilePath)}:{m.Info.StartLine} ({m.Info.ProjectName})");
            if (f.Members.Count > 8)
                sb.AppendLine("      " + Strings.Family_MoreMethods.With(f.Members.Count - 8));

            sb.AppendLine("    " + Strings.Family_Recommendation.With(Recommendation(f)));
            if (ReportMessages.Advice(f) is { } advice)
                sb.AppendLine("    " + advice);
            if (ReportMessages.Cost(f) is { } cost)
                sb.AppendLine("    " + cost);

            if (f.Evidence is { } e)
            {
                string pair = f.EvidencePair is { } p
                    ? Strings.Family_Pair.With(string.Join(" ↔ ", MemberLabels.Format([p.A, p.B], f.Members)))
                    : "";
                sb.AppendLine("    " + Strings.Family_Similarity.With(pair, e.Struct, e.Token, e.Containment, e.ApiJaccard));
            }
            else
                sb.AppendLine("    " + f.Kind switch
                {
                    CloneKind.ParametricT2P => Strings.Family_SameLiterals,
                    CloneKind.RenamedT2 => Strings.Family_SameNames,
                    _ => Strings.Family_SameTokens
                });

            if (f.Evidence is { Cos: > 0 } semantic)
                sb.AppendLine("    " + Strings.Family_Cosine.With(semantic.Cos));

            if (f.Fragments is { Count: > 0 })
            {
                var fr = f.Fragments[0];
                var more = f.Fragments.Count > 1 ? Strings.Family_MoreFragments.With(f.Fragments.Count - 1) : "";
                sb.AppendLine("    " + Strings.Family_Fragment.With(fr.StartLineA, fr.EndLineA, fr.StartLineB, fr.EndLineB, more));
            }

            AppendEdges(sb, f);
            if (f == topic[0] && ReportMessages.Topic(topic) is { } about)
                sb.AppendLine("    " + about);
        }
    }

    /// <summary>A family of similar methods can consist of several sets of copies. Each set is a finding of its own.</summary>
    private static void AppendCopySets(StringBuilder sb, CloneFamily f, IReadOnlyList<CopySet> sets)
    {
        int copies = sets.Sum(s => s.Members.Count);
        sb.AppendLine("    " + Strings.Sets_Title.With(sets.Count, copies, f.Members.Count));
        foreach (var set in sets.Take(MaxCopySets))
            sb.AppendLine(CultureInfo.CurrentCulture,
                $"      {set.Members.Count} × {MemberLabels.List([.. set.Members.Select(MemberId.Of)], f.Members, 4)}{(set.LiteralsDiffer ? Strings.Sets_LiteralsDiffer : "")}");
        if (sets.Count > MaxCopySets)
            sb.AppendLine("      " + Strings.Sets_More.With(sets.Count - MaxCopySets));
        if (copies == f.Members.Count) return;
        var inSets = sets.SelectMany(s => s.Members).ToHashSet(ReferenceEqualityComparer.Instance);
        sb.AppendLine("    " + Strings.Sets_Outside.With(MemberLabels.List([.. f.Members.Where(m => !inSets.Contains(m)).Select(MemberId.Of)], f.Members)));
    }

    private const int MaxCopySets = 8;

    /// <summary>P1: per-pair categories and evidence — which pairs are confirmed directly,
    /// with their own similarity numbers and matched fragments (not just the family's strongest edge).</summary>
    private static void AppendEdges(StringBuilder sb, CloneFamily f)
    {
        if (f.Edges is not { Count: > 0 } edges) return;
        var endpoints = edges.SelectMany(e => new[] { e.A, e.B }).Distinct(StringComparer.Ordinal).ToList();
        var labels = MemberLabels.Format(endpoints, f.Members);
        var labelOf = endpoints.Zip(labels).ToDictionary(x => x.First, x => x.Second, StringComparer.Ordinal);

        string unverified = f.UnverifiedPairs > 0 ? Strings.Edges_Unverified.With(f.UnverifiedPairs) : "";
        sb.AppendLine("    " + Strings.Edges_Title.With(edges.Count, unverified));
        foreach (var g in edges.Where(e => e.Evidence is null).GroupBy(e => e.Kind))
        {
            var pairs = g.Select(e => $"{labelOf[e.A]}↔{labelOf[e.B]}").ToList();
            var shown = string.Join(", ", pairs.Take(10));
            var more = pairs.Count > 10 ? $" … +{pairs.Count - 10}" : "";
            sb.AppendLine("      " + Strings.Edges_Hash.With(CloneKindLabels.Of(g.Key), shown + more));
        }
        var verified = edges.Where(e => e.Evidence is not null)
            .OrderByDescending(e => e.Evidence!.Score).ThenBy(e => e.A, StringComparer.Ordinal).ToList();
        foreach (var e in verified.Take(8))
        {
            var ev = e.Evidence!;
            string fr = e.Fragments is { Count: > 0 } frs
                ? Strings.Edges_Lines.With(frs[0].StartLineA, frs[0].EndLineA, frs[0].StartLineB, frs[0].EndLineB)
                : "";
            sb.AppendLine("      " + Strings.Edges_Pair.With(labelOf[e.A], labelOf[e.B], CloneKindLabels.Of(e.Kind), ev.Struct, ev.Token, ev.Containment, ev.ApiJaccard, fr));
        }
        if (verified.Count > 8)
            sb.AppendLine("      " + Strings.Edges_More.With(verified.Count - 8));
    }

    /// <summary>Fragment examples per informational reason; the full list is one option away.</summary>
    private const int MaxFragmentExamples = 10;

    private static string Recommendation(CloneFamily f)
    {
        return f.Review switch
        {
            ReviewLevel.Extract => Strings.Review_ExtractAt.With(f.Hint, f.RefactorLocation ?? Strings.Location_Unknown),
            ReviewLevel.Inspect => Strings.Review_Check.With(f.Hint),
            _ => Strings.Review_Info.With(f.Hint)
        };
    }

    private static string Short(string path) => PathUtil.Shorten(path);
}
