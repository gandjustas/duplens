using System.CommandLine;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using DupLens.Core;
using DupLens.Reporting;

namespace DupLens.Cli;

/// <summary>"duplens ci" fails the build on copies nobody would defend: new exact copies in production code that are long enough
/// to extract. Everything else is only counted.</summary>
internal static class CiCommand
{
    public static Command Build()
    {
        var command = new Command("ci", Strings.Command_Ci);
        var options = new ScanCommandLine(ci: true);
        options.AddTo(command);
        command.SetAction((parsed, ct) => CliApp.GuardAsync(guard => CheckAsync(guard.Settings = options.Resolve(parsed), ct), ct));

        var baseline = new Command("baseline", Strings.Command_CiBaseline);
        var baselineOptions = new ScanCommandLine(ci: true);
        baselineOptions.AddTo(baseline);
        baseline.SetAction((parsed, ct) => CliApp.GuardAsync(guard => SaveBaselineAsync(guard.Settings = baselineOptions.Resolve(parsed), ct), ct));
        command.Add(baseline);

        var path = new Argument<string>("path") { DefaultValueFactory = _ => ".", Description = Strings.Option_Path };
        var remove = new Option<bool>("--remove") { Description = Strings.Option_RemoveHook };
        var hook = new Command("install-hook", Strings.Command_CiHook) { path, remove };
        hook.SetAction((parsed, ct) => CliApp.GuardAsync(_ => GitHook.ChangeAsync(parsed.GetValue(path)!, parsed.GetValue(remove), ct), ct));
        command.Add(hook);
        return command;
    }

    private static async Task<int> CheckAsync(ScanSettings settings, CancellationToken ct)
    {
        CliApp.Notify(settings.Notices);
        var known = settings.BaselinePath is { } file ? BaselineReport.Load(file) : null; // before the scan: a wrong path should not cost minutes
        var result = await ScanAsync(settings, ct);
        var notes = new List<string>();
        if (known is null)
        {
            result = result with { Families = FamilyComparison.WithoutBaseline(result.Families) };
            notes.Add(Strings.Ci_NoBaseline);
        }
        else
        {
            result = result with { Families = FamilyComparison.Compare(known, result.Families) };
            notes.Add(Strings.Ci_Baseline.With(Path.GetRelativePath(settings.Folder, settings.BaselinePath!).Replace('\\', '/'), known.Count));
            if (known.Settings is not null && (known.Settings != Fingerprint(settings) || known.ToolVersion != ToolInfo.Version))
                notes.Add(Strings.Ci_BaselineDiffers.With(known.ToolVersion));
            if (FamilyComparison.Gone(known, result.Families) is > 0 and var gone) notes.Add(Strings.Ci_BaselineGone.With(gone));
        }

        await CliApp.WriteAsync(result, settings, new CiReportWriter(notes), ct);
        await GitHubOutput.WriteAsync(result, ct);
        if (settings.StrictLoad && result.LoadIssues is { Count: > 0 }) return CliApp.PartialLoad;
        return result.Families.Any(result.Fails) ? CliApp.Findings : CliApp.Clean;
    }

    private static async Task<int> SaveBaselineAsync(ScanSettings settings, CancellationToken ct)
    {
        CliApp.Notify(settings.Notices);
        var result = await ScanAsync(settings, ct);
        CliApp.Notify(ReportMessages.Of(result));
        if (settings.StrictLoad && result.LoadIssues is { Count: > 0 }) return CliApp.PartialLoad;
        string file = settings.BaselinePath ?? Path.Combine(settings.Folder, ScanCommandLine.DefaultBaseline);
        Directory.CreateDirectory(Path.GetDirectoryName(file)!);
        int count = await BaselineFile.WriteAsync(file, result.Families, ToolInfo.Version, Fingerprint(settings), ct);
        Console.WriteLine(Strings.Ci_BaselineSaved.With(file, count));
        return CliApp.Clean;
    }

    private static async Task<ScanResult> ScanAsync(ScanSettings settings, CancellationToken ct)
    {
        var result = await CliApp.RunScannerAsync(settings, ct) with { IsGate = true };
        // Green only because nothing was read is worse than red.
        if (result.ProjectsAnalyzed == 0) throw new InvalidOperationException(string.Join(' ', [Strings.Ci_NothingRead, .. ReportMessages.Of(result)]));
        if (result.UnitsAnalyzed == 0) CliApp.Notify([Strings.Ci_NoMethods]); // a new project may have none yet
        return result;
    }

    /// <summary>Settings that change what is found. With other ones the baseline may miss copies or know extra ones.</summary>
    private static string Fingerprint(ScanSettings settings)
    {
        var o = settings.Options;
        string text = JsonSerializer.Serialize(new
        {
            o.MinTokens, o.MinStatements, Tests = o.Tests.ToString(), Excludes = o.Excludes?.Order(StringComparer.Ordinal), Projects = o.Projects?.Order(StringComparer.Ordinal),
            o.Semantic, o.Profile, o.CopySize,
        });
        return Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(text)))[..16];
    }
}
