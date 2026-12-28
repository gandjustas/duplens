using DupLens.Core;
using Microsoft.CodeAnalysis.Sarif;
using Newtonsoft.Json;

namespace DupLens.Reporting;

/// <summary>SARIF 2.1.0 report (§11): one result per family, members as relatedLocations,
/// stable partialFingerprints for GitHub code scanning / baseline. Rules: DUP001 exact/renamed,
/// DUP002 gapped, DUP003 semantic, DUP004 parametric. Informational findings (DUP005–DUP007) are counted in
/// notifications and become results only with --informational full.</summary>
public sealed class SarifReportWriter : IReportWriter
{
    public string Format => "sarif";

    public async Task WriteAsync(ScanResult result, string? outDir, CancellationToken ct)
    {
        var rules = new List<ReportingDescriptor>
        {
            Rule("DUP001", Strings.Rule_DUP001, Strings.Rule_DUP001_About, FailureLevel.Warning),
            Rule("DUP002", Strings.Rule_DUP002, Strings.Rule_DUP002_About, FailureLevel.Warning),
            Rule("DUP003", Strings.Rule_DUP003, Strings.Rule_DUP003_About, FailureLevel.Warning),
            Rule("DUP004", Strings.Rule_DUP004, Strings.Rule_DUP004_About, FailureLevel.Warning),
            Rule("DUP005", Strings.Rule_DUP005, Strings.Rule_DUP005_About, FailureLevel.Note),
            Rule("DUP006", Strings.Rule_DUP006, Strings.Rule_DUP006_About, FailureLevel.Note),
            Rule("DUP007", Strings.Rule_DUP007, Strings.Rule_DUP007_About, FailureLevel.Note),
        };
        var ruleIndex = new Dictionary<string, int>(StringComparer.Ordinal) { ["DUP001"] = 0, ["DUP002"] = 1, ["DUP003"] = 2, ["DUP004"] = 3, ["DUP005"] = 4, ["DUP006"] = 5, ["DUP007"] = 6 };

        var results = new List<Result>();
        bool full = result.Informational == InformationalDetail.Full;
        foreach (var f in result.Families.Where(f => full || Baseline.IsLogical(f)))
        {
            string ruleId = RuleId(f.Kind);
            var members = f.Members;
            var primary = members[0].Info;
            var sarifResult = new Result
            {
                RuleId = ruleId,
                RuleIndex = ruleIndex[ruleId],
                Level = result.IsGate && result.Fails(f) ? FailureLevel.Error : f.Change != FamilyChange.Uncompared
                    ? (result.BlocksAgainstBaseline(f) ? FailureLevel.Warning : FailureLevel.Note)
                    : (Baseline.IsLogical(f) ? FailureLevel.Warning : FailureLevel.Note),
                Message = new Message
                {
                    Text = Strings.Sarif_Message.With(CloneKindLabels.Of(f), members.Count, members.Max(m => m.Info.TokenCount), f.Priority,
                        f.IsNew ? Strings.Family_New : "", f.Hint, ReportMessages.Advice(f)).TrimEnd(),
                },
                Locations = new List<Location> { ToLocation(primary) },
                RelatedLocations = members.Select(m => ToLocation(m.Info)).ToList(),
                PartialFingerprints = new Dictionary<string, string>(StringComparer.Ordinal)
                {
                    ["familyFingerprint/v1"] = f.FamilyFingerprint.ToHex(),
                },
            };
            results.Add(sarifResult);
        }

        var notifications = ReportMessages.Of(result).Concat(result.SemanticWarning is { } semantic ? [semantic] : [])
            .Select(text => new Notification { Level = FailureLevel.Warning, Message = new Message { Text = text } })
            .Concat(ReportMessages.Semantic(result)
                .Concat(ReportMessages.NearCopies(NearCopy.Groups(result.Families)) is { } near ? [near] : [])
                .Concat(ReportMessages.ExtendedCopies(result.ExtendedCopies) is { } copies ? [copies] : []).Concat(ReportMessages.Fragments(result.Fragments) is { } fragments ? [fragments] : [])
                .Concat(InformationalSummary.Of(result.Families).Select(ReportMessages.Informational))
                .Select(text => new Notification { Level = FailureLevel.Note, Message = new Message { Text = text } })).ToList();
        var log = new SarifLog
        {
            Version = SarifVersion.Current,
            SchemaUri = new Uri("https://json.schemastore.org/sarif-2.1.0.json", UriKind.Absolute),
            Runs = new List<Run>
            {
                new()
                {
                    Tool = new Tool
                    {
                        Driver = new ToolComponent
                        {
                            Name = "DupLens",
                            Version = ToolInfo.Version,
                            InformationUri = new Uri("https://github.com/gandjustas/duplens", UriKind.Absolute),
                            Rules = rules,
                        },
                    },
                    Invocations = notifications.Count == 0 ? null
                        : [new Invocation { ExecutionSuccessful = true, ToolExecutionNotifications = notifications }],
                    Results = results,
                },
            },
        };

        string dir = outDir ?? ".";
        Directory.CreateDirectory(dir);
        string file = Path.Combine(dir, "duplens-report.sarif");
        string json = JsonConvert.SerializeObject(log, Formatting.Indented);
        await File.WriteAllTextAsync(file, json, ct);
        await Console.Out.WriteLineAsync(Strings.Sarif_File.With(Path.GetFullPath(file)));
    }

    private static string RuleId(CloneKind kind) => kind switch
    {
        CloneKind.ExactT1 or CloneKind.RenamedT2 => "DUP001",
        CloneKind.GappedT3 => "DUP002",
        CloneKind.SemanticT4 => "DUP003",
        CloneKind.ParametricT2P => "DUP004",
        CloneKind.SharedFile => "DUP006",
        CloneKind.FrameworkTemplate => "DUP007",
        _ => "DUP005",
    };


    private static ReportingDescriptor Rule(string id, string name, string desc, FailureLevel level) => new()
    {
        Id = id,
        Name = name,
        ShortDescription = new MultiformatMessageString { Text = name },
        FullDescription = new MultiformatMessageString { Text = desc },
        DefaultConfiguration = new ReportingConfiguration { Level = level },
    };

    private static Location ToLocation(UnitInfo info) => new()
    {
        PhysicalLocation = new PhysicalLocation
        {
            ArtifactLocation = new ArtifactLocation { Uri = new Uri(info.FilePath, UriKind.RelativeOrAbsolute) },
            Region = new Microsoft.CodeAnalysis.Sarif.Region { StartLine = info.StartLine, EndLine = info.EndLine },
        },
    };
}
