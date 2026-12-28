using System.Globalization;
using DupLens.Core;
using Spectre.Console;

namespace DupLens.Reporting;

public sealed class ConsoleReportWriter : IReportWriter
{
    public string Format => "console";

    public Task WriteAsync(ScanResult result, string? outDir, CancellationToken ct)
    {
        // wide layout when piped/redirected (CI logs, files) instead of the 80-col fallback
        if (Console.IsOutputRedirected)
            AnsiConsole.Profile.Width = Math.Max(AnsiConsole.Profile.Width, 180);

        string summary = Strings.Console_Summary.With(result.UnitsAnalyzed, result.FilesAnalyzed, result.ProjectsAnalyzed, result.Elapsed.TotalSeconds,
            result.FromCache ? Strings.Text_FromCache : result.LoaderUsed);
        AnsiConsole.MarkupLine($"[bold blue]DupLens[/] [grey]{ToolInfo.Version}[/]: {Markup.Escape(summary)}");

        foreach (string w in ReportMessages.Of(result))
            AnsiConsole.MarkupLine($"[yellow]{Markup.Escape(Strings.Text_Warning.With(w))}[/]");
        foreach (string line in ReportMessages.Semantic(result))
            AnsiConsole.MarkupLine($"[grey]{Markup.Escape(line)}[/]");

        var main = result.Families.Where(f => !f.IsTest && !f.IsMixed && Baseline.IsLogical(f)).ToList();
        var tests = result.Families.Where(f => f.IsTest && Baseline.IsLogical(f)).ToList();
        var mixed = result.Families.Where(f => f.IsMixed && Baseline.IsLogical(f)).ToList();
        var informational = InformationalSummary.Of(result.Families);
        int newCount = result.Families.Count(f => f.IsNew);
        if (newCount > 0)
            AnsiConsole.MarkupLine($"[red]{Markup.Escape(Strings.Console_NewFamilies.With(newCount))}[/]");

        if (main.Count == 0 && tests.Count == 0 && mixed.Count == 0)
            AnsiConsole.MarkupLine($"[green]{Markup.Escape(Strings.Text_NoDuplicates)}[/]");

        if (main.Count > 0)
        {
            WriteTitle(Strings.Section_Main);
            AnsiConsole.Write(BuildTable(result, main));
        }

        if (tests.Count > 0)
        {
            WriteTitle(Strings.Section_Tests);
            AnsiConsole.Write(BuildTable(result, tests));
        }

        if (mixed.Count > 0)
        {
            WriteTitle(Strings.Section_Mixed);
            AnsiConsole.Write(BuildTable(result, mixed));
        }

        var near = NearCopy.Groups(result.Families);
        if (ReportMessages.NearCopies(near) is { } about)
        {
            WriteTitle(Strings.Near_Title);
            AnsiConsole.MarkupLine(Markup.Escape(about));
            foreach (var g in near.Take(ReportMessages.MaxNearCopies))
                AnsiConsole.MarkupLine("  • " + Markup.Escape(ReportMessages.NearGroup(g)));
            if (result.Informational == InformationalDetail.Full) AnsiConsole.Write(BuildTable(result, near.SelectMany(g => g.Pairs).ToList()));
            else if (near.Count > ReportMessages.MaxNearCopies) AnsiConsole.MarkupLine($"  [grey]{Markup.Escape(Strings.Text_More.With(near.Count - ReportMessages.MaxNearCopies))}[/]");
        }

        if (ReportMessages.ExtendedCopies(result.ExtendedCopies) is { } aboutCopies)
        {
            WriteTitle(Strings.Copies_Title);
            AnsiConsole.MarkupLine(Markup.Escape(aboutCopies));
            int shown = result.Informational == InformationalDetail.Full ? int.MaxValue : ReportMessages.MaxExtendedCopies;
            foreach (var c in result.ExtendedCopies!.Take(shown))
                AnsiConsole.MarkupLine("  • " + Markup.Escape(ReportMessages.ExtendedCopy(c)));
            if (result.ExtendedCopies!.Count > shown) AnsiConsole.MarkupLine($"  [grey]{Markup.Escape(Strings.Text_More.With(result.ExtendedCopies.Count - shown))}[/]");
        }

        if (ReportMessages.Fragments(result.Fragments) is { } fragments)
        {
            WriteTitle(Strings.Fragments_Title);
            AnsiConsole.MarkupLine(Markup.Escape(fragments));
            int shown = result.Informational == InformationalDetail.Full ? int.MaxValue : ReportMessages.MaxFragments;
            foreach (var f in result.Fragments!.Listed.Take(shown))
                AnsiConsole.MarkupLine("  • " + Markup.Escape(ReportMessages.SharedFragment(f)));
            if (result.Fragments.Listed.Count > shown) AnsiConsole.MarkupLine($"  [grey]{Markup.Escape(Strings.Text_More.With(result.Fragments.Listed.Count - shown))}[/]");
        }

        if (informational.Count > 0)
        {
            WriteTitle(Strings.Console_Informational);
            foreach (var g in informational)
            {
                AnsiConsole.MarkupLine(Markup.Escape(ReportMessages.Informational(g)));
                if (result.Informational == InformationalDetail.Full) AnsiConsole.Write(BuildTable(result, g.Families));
            }
        }

        return Task.CompletedTask;
    }

    private static void WriteTitle(string title) => AnsiConsole.Write(new Rule($"[bold]{Markup.Escape(title)}[/]").LeftJustified());

    private static Table BuildTable(ScanResult result, IReadOnlyList<CloneFamily> families)
    {
        var table = new Table().Border(TableBorder.Rounded);
        table.AddColumn("#");
        foreach (string column in new[]
        {
            Strings.Column_Kind, Strings.Column_Members, Strings.Column_Tokens, Strings.Column_Priority, Strings.Column_FanIn,
            Strings.Column_Evidence, Strings.Column_Where, Strings.Column_Hint,
        })
            table.AddColumn(Markup.Escape(column));

        foreach (var (f, number) in Topics.Group(families).SelectMany((topic, t) => topic.Select((f, k) => (f, k == 0 ? $"{t + 1}" : $"{t + 1}.{k + 1}"))))
        {
            string color = f.Kind switch
            {
                CloneKind.ExactT1 => "red",
                CloneKind.RenamedT2 => "orange1",
                CloneKind.ParametricT2P => "yellow",
                CloneKind.GappedT3 => "blue",
                CloneKind.SemanticT4 => "purple",
                CloneKind.ShapeOnly or CloneKind.GuardLike or CloneKind.SharedFile or CloneKind.FrameworkTemplate => "grey",
                _ => "white",
            };
            string kind = $"[{color}]{Markup.Escape(CloneKindLabels.Of(f))}[/]";
            if (f.IsNew) kind += $" [red]{Strings.Tag_New}[/]";
            if (Baseline.IsLogical(f) && f.CopySets() is { Count: > 1 } sets) kind += $" [grey]{Strings.Tag_Sets.With(sets.Count)}[/]";
            else if (f.Satellites is { Count: > 0 } sat) kind += $" [grey]{Strings.Tag_Satellites.With(sat.Count)}[/]";

            string evidence = f.Evidence is { } e
                ? $"S{e.Struct:F2} T{e.Token:F2}\nC{e.Containment:F2} A{e.ApiJaccard:F2}"
                : f.Kind is CloneKind.ShapeOnly or CloneKind.GuardLike or CloneKind.SharedFile or CloneKind.FrameworkTemplate ? "shape=" : "hash=";
            if (f.Fragments is { Count: > 0 })
            {
                var fr = f.Fragments[0];
                evidence += $"\n[grey]{fr.StartLineA}–{fr.EndLineA} ≈ {fr.StartLineB}–{fr.EndLineB}[/]";
                if (f.Fragments.Count > 1) evidence += $" [grey]+{f.Fragments.Count - 1}[/]";
            }

            var where = string.Join("\n", f.Members.Take(6).Select(m =>
                $"{Markup.Escape(PathUtil.Shorten(m.Info.FilePath))}:{m.Info.StartLine} [grey]{Markup.Escape(m.Info.OwnerType)}.{Markup.Escape(m.Info.Name)}[/]"));
            if (f.Members.Count > 6) where += $"\n[grey]… +{f.Members.Count - 6}[/]";

            string ci = f.Change == FamilyChange.Uncompared ? "" : $"{ReportMessages.Change(f.Change)} {(result.BlocksAgainstBaseline(f) ? Strings.Tag_Block : "")} ";
            string hint = Markup.Escape($"{ci}{ReportMessages.Review(f.Review)} · {f.Hint} {ReportMessages.Advice(f)} {f.RefactorLocation}");

            table.AddRow(number, kind, f.Members.Count.ToString(CultureInfo.CurrentCulture),
                f.Members.Max(m => m.Info.TokenCount).ToString(CultureInfo.CurrentCulture),
                f.Priority.ToString("F0", CultureInfo.CurrentCulture), f.FanIn.ToString(CultureInfo.CurrentCulture), evidence, where, hint);
        }
        return table;
    }
}
