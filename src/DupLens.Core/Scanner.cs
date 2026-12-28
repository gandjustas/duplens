using System.Diagnostics;

namespace DupLens.Core;

public sealed class Scanner(IUnitSource source, ISemanticStage? semantic = null)
{
    public async Task<ScanResult> RunAsync(ScanOptions options, CancellationToken ct)
    {
        var sw = Stopwatch.StartNew();
        try
        {
            UnitBatch batch;
            using (StageClock.Measure("source:total"))
                batch = await source.ExtractAsync(options, ct);
            batch = batch with { Units = InReportOrder(batch.Units) };
            var warnings = batch.Warnings.ToList();
            if (batch.ProjectsAnalyzed == 0)
                warnings.Add(Strings.Warn_NoProjects);
            IReadOnlyList<CloneFamily> families;
            using (StageClock.Measure("group"))
                families = DuplicateGrouper.Group(batch.Units, options.Tests, options.Profile, batch.ProjectReferences, batch.LinkedSources, warnings: warnings);

            SemanticResult outcome;
            using (StageClock.Measure("semantic"))
                outcome = !options.Semantic ? new SemanticResult(families, SemanticStatus.Disabled)
                    : semantic is null ? new SemanticResult(families, SemanticStatus.Skipped, Strings.Semantic_NotConnected)
                    : await semantic.AnalyzeAsync(batch, families, options, ct);
            using (StageClock.Measure("rank"))
                families = Recommendations.Rank(DuplicateGrouper.MergeDivergent(outcome.Families), options.CopySize);
            IReadOnlyList<ExtendedCopy> copies;
            using (StageClock.Measure("copies"))
                copies = ExtendedCopies.Find(batch.Units, families, ct);
            SharedFragments fragments;
            using (StageClock.Measure("fragments"))
                fragments = SharedFragments.Find(batch.Units, families, copies, ct);
            sw.Stop();
            string solutionDir = Directory.Exists(options.Path)
                ? Path.GetFullPath(options.Path)
                : Path.GetDirectoryName(Path.GetFullPath(options.Path))!;
            var (revision, dirty) = await GitInfo.TryGetAsync(solutionDir, ct);
            var projects = batch.Units.Select(u => u.Info.ProjectName)
                .Distinct(StringComparer.OrdinalIgnoreCase).OrderBy(x => x, StringComparer.OrdinalIgnoreCase).ToList();
            return new ScanResult(
                families,
                batch.Units.Count,
                batch.FilesAnalyzed,
                batch.ProjectsAnalyzed,
                sw.Elapsed,
                batch.FromCache,
                batch.LoaderUsed,
                warnings,
                batch.LoadDiagnostics,
                projects,
                revision,
                dirty, outcome.Status, outcome.Warning, outcome.Diagnostics, batch.LoadIssues,
                SemanticScopes: outcome.Scopes, Fragments: fragments, ExtendedCopies: copies);
        }
        finally
        {
            (source as IDisposable)?.Dispose();
        }
    }

    /// <summary>The cache lists projects by dependencies and a loader as the solution does.</summary>
    private static List<ExtractedUnit> InReportOrder(IReadOnlyList<ExtractedUnit> units) => [.. units.OrderBy(u => u.Info, ReportOrder.Instance)];
}
