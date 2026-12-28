using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;
using DupLens.Core;

namespace DupLens.Reporting;

/// <summary>Streams the report to a temporary file and swaps it in only when complete: large reports do
/// not have to fit in memory as one string, and an interrupted write keeps the previous report.</summary>
/// <param name="details">Adds tokens, fingerprints, API sets and other detection features of every method.</param>
public sealed class JsonReportWriter(bool details = false) : IReportWriter
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        Converters = { new Hash128JsonConverter(), new JsonStringEnumConverter() },
    };

    public string Format => "json";

    public async Task WriteAsync(ScanResult result, string? outDir, CancellationToken ct)
    {
        var payload = new
        {
            tool = "DupLens",
            schemaVersion = BaselineReport.SchemaVersion,
            toolVersion = ToolInfo.Version,
            generatedAtUtc = DateTime.UtcNow,
            language = CultureInfo.CurrentUICulture.TwoLetterISOLanguageName,
            result = CompactReport.Of(result, details),
        };

        string dir = outDir ?? ".";
        Directory.CreateDirectory(dir);
        string file = Path.Combine(dir, "duplens-report.json");
        string temp = $"{file}.tmp-{Guid.NewGuid():N}";
        try
        {
            await using (var stream = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None, 1 << 16, useAsync: true))
                await JsonSerializer.SerializeAsync(stream, payload, JsonOptions, ct);
            File.Move(temp, file, overwrite: true);
        }
        catch
        {
            File.Delete(temp);
            throw;
        }
        await Console.Out.WriteLineAsync(Strings.Json_File.With(Path.GetFullPath(file)));
    }
}
