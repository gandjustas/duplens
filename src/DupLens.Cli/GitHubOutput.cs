using System.Text;
using DupLens.Core;
using DupLens.Reporting;

namespace DupLens.Cli;

/// <summary>In GitHub Actions blocking findings are also shown in the pull request and in the summary of the run.
/// SARIF alone is not enough: a private repository needs a paid plan to show it.</summary>
internal static class GitHubOutput
{
    private const int MaxAnnotations = 10; // GitHub shows no more from one step

    public static async Task WriteAsync(ScanResult result, CancellationToken ct)
    {
        if (Environment.GetEnvironmentVariable("GITHUB_ACTIONS") != "true") return;
        string root = Environment.GetEnvironmentVariable("GITHUB_WORKSPACE") ?? Environment.CurrentDirectory;
        var failing = result.Families.Where(result.Fails).ToList();
        foreach (var f in failing.Take(MaxAnnotations))
            Console.WriteLine(Annotation(f, root));
        if (Environment.GetEnvironmentVariable("GITHUB_STEP_SUMMARY") is { Length: > 0 } summary)
            await File.AppendAllTextAsync(summary, Summary(result, failing, root), new UTF8Encoding(false), ct);
    }

    internal static string Annotation(CloneFamily f, string root)
    {
        var place = Places(f)[0].Info;
        string message = $"{Title(f)}: {string.Join(" ↔ ", Places(f).Take(4).Select(m => $"{m.Info.OwnerType}.{m.Info.Name}"))}. {ReportMessages.Advice(f)}".TrimEnd();
        return $"::error file={Property(Relative(root, place.FilePath))},line={place.StartLine},endLine={place.EndLine},title=DupLens::{Data(message)}";
    }

    internal static string Summary(ScanResult result, IReadOnlyList<CloneFamily> failing, string root)
    {
        var text = new StringBuilder().Append("### DupLens\n\n").Append(CiReportWriter.Verdict(result)).Append("\n\n");
        if (failing.Count > 0)
        {
            text.Append("| ").Append(Strings.Ci_ColumnFinding).Append(" | ").Append(Strings.Ci_ColumnWhere).Append(" |\n|---|---|\n");
            foreach (var f in failing.Take(50))
                text.Append("| ").Append(Cell(Title(f))).Append(" | ").AppendJoin("<br>", Places(f).Take(8).Select(m =>
                    Cell($"{m.Info.OwnerType}.{m.Info.Name}") + " " + Cell($"{Relative(root, m.Info.FilePath)}:{m.Info.StartLine}"))).Append(" |\n");
            text.Append('\n');
        }
        return text.Append(CiReportWriter.Others(result)).Append("\n\n").ToString();
    }

    private static string Title(CloneFamily f) => Strings.Ci_Finding.With(CloneKindLabels.Of(f), Places(f).Count, Places(f).Max(m => m.Info.TokenCount));

    /// <summary>The methods that fail the build, those added since the baseline first.</summary>
    private static List<ExtractedUnit> Places(CloneFamily f)
    {
        var blocking = f.ExactSubgroups?.Where(s => s.Blocks).SelectMany(s => s.Members).ToHashSet(StringComparer.Ordinal);
        var members = blocking is { Count: > 0 } ? f.Members.Where(m => blocking.Contains(MemberId.Of(m))) : f.Members;
        return [.. members.OrderBy(m => f.AddedMembers?.Contains(MemberId.Of(m), StringComparer.Ordinal) == true ? 0 : 1)];
    }

    private static string Relative(string root, string file) => Path.GetRelativePath(root, file).Replace('\\', '/');

    private static string Cell(string text) => text.Replace("|", "\\|", StringComparison.Ordinal).Replace("<", "&lt;", StringComparison.Ordinal);

    private static string Data(string text) =>
        text.Replace("%", "%25", StringComparison.Ordinal).Replace("\r", "%0D", StringComparison.Ordinal).Replace("\n", "%0A", StringComparison.Ordinal);

    private static string Property(string text) => Data(text).Replace(":", "%3A", StringComparison.Ordinal).Replace(",", "%2C", StringComparison.Ordinal);
}
