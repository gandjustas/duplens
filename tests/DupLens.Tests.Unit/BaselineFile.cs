using System.Text.Json;
using System.Text.Json.Serialization;
using DupLens.Core;
using DupLens.Reporting;

namespace DupLens.Tests.Unit;

/// <summary>Writes a baseline in the current schema or exactly as releases up to 0.8 did.</summary>
internal static class BaselineFile
{
    public const string Current = "schema 2", Legacy = "schema 1";

    private static readonly JsonSerializerOptions LegacyOptions = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        Converters = { new Hash128JsonConverter(), new JsonStringEnumConverter() },
    };

    public static async Task<string> WriteAsync(string dir, string schema, params IEnumerable<CloneFamily> families)
    {
        Directory.CreateDirectory(dir);
        var result = new ScanResult(Recommendations.Rank(families), 0, 0, 0, TimeSpan.Zero, false, "msbuild", [], []);
        string path = Path.Combine(dir, "duplens-report.json");
        if (schema == Legacy)
            await File.WriteAllTextAsync(path, JsonSerializer.Serialize(new { tool = "DupLens", toolVersion = "0.8.0", result }, LegacyOptions));
        else
            await new JsonReportWriter().WriteAsync(result, dir, CancellationToken.None);
        return path;
    }
}
