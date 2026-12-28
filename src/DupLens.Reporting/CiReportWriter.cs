using System.Text;
using DupLens.Core;

namespace DupLens.Reporting;

/// <summary>Text of "duplens ci": findings that fail the build in full, everything else in one line, the verdict last.</summary>
/// <param name="notes">What the gate compared with.</param>
public sealed class CiReportWriter(IReadOnlyList<string> notes) : IReportWriter
{
    public string Format => "text";

    public Task WriteAsync(ScanResult result, string? outDir, CancellationToken ct)
    {
        var sb = new StringBuilder();
        sb.AppendLine(Strings.Text_Analyzed.With(result.UnitsAnalyzed, result.FilesAnalyzed, result.ProjectsAnalyzed, result.Elapsed.TotalSeconds,
            result.FromCache ? Strings.Text_FromCache : result.LoaderUsed));
        foreach (string note in notes) sb.AppendLine(note);
        foreach (string message in ReportMessages.Of(result)) sb.AppendLine(Strings.Text_Warning.With(message));

        TextReportWriter.AppendSection(sb, result, Strings.Ci_Failing, result.Families.Where(result.Fails).ToList());
        sb.AppendLine();
        sb.AppendLine(Others(result));
        sb.AppendLine(Verdict(result));
        return TextReportWriter.WriteTextAsync(sb.ToString(), outDir, ct);
    }

    public static string Others(ScanResult result) => Strings.Ci_Others.With(
        result.Families.Count(f => Baseline.IsLogical(f) && !result.Fails(f)), NearCopy.Groups(result.Families).Count,
        result.ExtendedCopies?.Count ?? 0, result.Fragments?.Listed.Count ?? 0);

    public static string Verdict(ScanResult result) => result.Families.Count(result.Fails) is > 0 and var failing ? Strings.Ci_Failed.With(failing) : Strings.Ci_Passed;
}
