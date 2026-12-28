using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;

namespace DupLens.Core;

/// <summary>The baseline of "duplens ci" that is kept in the repository: only what the comparison reads, one method per line,
/// sorted, without lines and time. The same code gives the same file, and a diff shows what was accepted.</summary>
public static class BaselineFile
{
    public const int SchemaVersion = 1;
    internal const string Kind = "baseline";

    private static readonly JsonSerializerOptions Readable = new() { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    /// <returns>How many groups are recorded.</returns>
    public static async Task<int> WriteAsync(string path, IEnumerable<CloneFamily> families, string toolVersion, string settings, CancellationToken ct)
    {
        var groups = families.Where(Baseline.IsLogical).Select(Group).Order(StringComparer.Ordinal).ToList();
        string text = $$"""
            {
              "tool": "DupLens",
              "kind": "{{Kind}}",
              "schemaVersion": {{SchemaVersion}},
              "toolVersion": {{Quote(toolVersion)}},
              "settings": {{Quote(settings)}},
              "families": [
            """.ReplaceLineEndings("\n") + (groups.Count == 0 ? "" : "\n" + string.Join(",\n", groups) + "\n  ") + "]\n}\n";
        await File.WriteAllTextAsync(path, text, new UTF8Encoding(false), ct);
        return groups.Count;
    }

    private static string Group(CloneFamily f)
    {
        var members = f.Members.OrderBy(m => m.Info.ProjectName, StringComparer.Ordinal).ThenBy(m => m.Info.SymbolKey, StringComparer.Ordinal)
            .ThenBy(m => m.ShapeHash.ToHex(), StringComparer.Ordinal).ToList();
        var ids = members.Select(MemberId.Of).ToList();
        var exact = (f.ExactSubgroups ?? []).Select(s => s.Members.Select(id => ids.IndexOf(id)).Distinct().Order().ToList())
            .OrderBy(s => s[0]).Select(s => $"[{string.Join(", ", s)}]");
        return "    { \"members\": [\n" +
            string.Join(",\n", members.Select(m => $"        {{ \"project\": {Quote(m.Info.ProjectName)}, \"symbol\": {Quote(m.Info.SymbolKey)}, \"shape\": \"{m.ShapeHash.ToHex()}\" }}")) +
            $"\n      ], \"exact\": [{string.Join(", ", exact)}] }}";
    }

    private static string Quote(string text) => JsonSerializer.Serialize(text, Readable);
}
