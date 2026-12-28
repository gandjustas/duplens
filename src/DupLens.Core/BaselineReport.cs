using System.IO.Hashing;
using System.Text;
using System.Text.Json;

namespace DupLens.Core;

/// <summary>What was known at an earlier moment.</summary>
/// <param name="Settings">Fingerprint of the settings, only in a file of "duplens ci baseline".</param>
public sealed record KnownFamilies(string? ToolVersion, string? Settings)
{
    internal List<BaselineReport.Family> Families { get; init; } = [];
    public int Count => Families.Count;
}

/// <summary>Reads the logical families of an earlier JSON report or of a baseline file. Schema 2 keeps methods in one directory
/// ("units") referenced by index; reports up to 0.8 embed every method into its families and carry no
/// schema version.</summary>
public static class BaselineReport
{
    public const int SchemaVersion = 2;

    internal sealed record Member(string Project, string Symbol, string Shape, string Content, string Calls,
        int Tokens, int Statements, bool Template);

    internal sealed record Family(List<Member> Members, List<HashSet<(string Project, string Symbol)>> Subgroups);

    /// <summary>Equal for methods that make the same calls; pre-0.5.1 subgroups are rebuilt from it.</summary>
    public static Hash128 CallsHash(ExtractedUnit unit) =>
        Hash128.FromBytes(XxHash128.Hash(Encoding.UTF8.GetBytes(Recommendations.CallsKey(unit))));

    /// <exception cref="InvalidDataException">Not a baseline, or one of a newer format.</exception>
    public static KnownFamilies Load(string path)
    {
        if (!File.Exists(path)) throw new FileNotFoundException(Strings.Path_NotFound.With(path));
        try
        {
            return Read(path);
        }
        catch (Exception ex) when (ex is JsonException or KeyNotFoundException or InvalidOperationException or FormatException)
        {
            throw new InvalidDataException(Strings.Baseline_Damaged.With(path, ex.Message), ex);
        }
    }

    private static KnownFamilies Read(string path)
    {
        using var stream = File.OpenRead(path);
        using var doc = JsonDocument.Parse(stream);
        var root = doc.RootElement;
        if (root.ValueKind == JsonValueKind.Object && Optional(root, "kind") == BaselineFile.Kind) return ReadFile(root);
        if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty("tool", out var tool) || tool.GetString() != "DupLens" ||
            !root.TryGetProperty("result", out var result) || !result.TryGetProperty("families", out var families) ||
            families.ValueKind != JsonValueKind.Array)
            throw new InvalidDataException(Strings.Baseline_NotReport);
        int schema = root.TryGetProperty("schemaVersion", out var version) ? version.GetInt32() : 1;
        if (schema > SchemaVersion)
            throw new InvalidDataException(Strings.Baseline_Newer.With(schema, SchemaVersion));

        List<Member>? units = schema == 1 ? null
            : result.TryGetProperty("units", out var directory) && directory.ValueKind == JsonValueKind.Array
                ? directory.EnumerateArray().Select(u => ReadMember(u, Optional(u, "callsHash"))).ToList()
                : throw new InvalidDataException(Strings.Baseline_NoUnits);
        Member UnitAt(JsonElement index) =>
            index.TryGetInt32(out int i) && i >= 0 && i < units!.Count ? units[i]
                : throw new InvalidDataException(Strings.Baseline_BadReference);

        var logical = new List<Family>();
        foreach (var family in families.EnumerateArray())
        {
            if (!Enum.TryParse<CloneKind>(family.GetProperty("kind").GetString(), out var kind) || !Enum.IsDefined(kind))
                throw new InvalidDataException(Strings.Baseline_UnknownKind);
            if (!Baseline.IsLogicalKind(kind)) continue;
            var members = family.GetProperty("members").EnumerateArray()
                .Select(m => units is null ? ReadMember(m, CallsOf(m)) : UnitAt(m)).ToList();
            if (members.Count < 2) throw new InvalidDataException(Strings.Baseline_BadFamily);
            logical.Add(new Family(members, SubgroupsOf(family, members, member =>
                units is null ? MemberId.Split(member.GetString()!) : (UnitAt(member).Project, UnitAt(member).Symbol))));
        }
        return new KnownFamilies(Optional(root, "toolVersion"), null) { Families = logical };
    }

    private static KnownFamilies ReadFile(JsonElement root)
    {
        int schema = root.GetProperty("schemaVersion").GetInt32();
        if (schema > BaselineFile.SchemaVersion) throw new InvalidDataException(Strings.Baseline_Newer.With(schema, BaselineFile.SchemaVersion));
        return new KnownFamilies(Required(root, "toolVersion"), Required(root, "settings"))
        {
            Families = root.GetProperty("families").EnumerateArray().Select(f =>
            {
                var members = f.GetProperty("members").EnumerateArray()
                    .Select(m => new Member(Required(m, "project"), Required(m, "symbol"), Required(m, "shape"), "", "", 0, 0, false)).ToList();
                if (members.Count < 2) throw new InvalidDataException(Strings.Baseline_BadFamily);
                return new Family(members, f.GetProperty("exact").EnumerateArray().Select(set => set.EnumerateArray().Select(i =>
                    i.TryGetInt32(out int at) && at >= 0 && at < members.Count ? (members[at].Project, members[at].Symbol)
                        : throw new InvalidDataException(Strings.Baseline_BadReference)).ToHashSet()).ToList());
            }).ToList(),
        };
    }

    private static Member ReadMember(JsonElement unit, string calls)
    {
        var info = unit.GetProperty("info");
        return new Member(Required(info, "projectName"), Required(info, "symbolKey"), Required(unit, "shapeHash"),
            Optional(unit, "contentSig"), calls,
            IntOf(info, "tokenCount"), IntOf(info, "statementCount"), BoolOf(unit, "isFrameworkTemplate"));
    }

    /// <summary>Explicit exactSubgroups when present (0.5.1+ reports), otherwise reconstructed from member
    /// data (shape+content+calls, extractable size) — the same criteria Recommendations uses, so
    /// pre-0.5.1 baselines keep working.</summary>
    private static List<HashSet<(string, string)>> SubgroupsOf(
        JsonElement family, List<Member> members, Func<JsonElement, (string Project, string Symbol)> idOf)
    {
        if (family.TryGetProperty("exactSubgroups", out var explicitGroups) && explicitGroups.ValueKind == JsonValueKind.Array)
            return explicitGroups.EnumerateArray()
                .Select(g => g.GetProperty("members").EnumerateArray().Select(idOf).Where(id => id.Project.Length > 0).ToHashSet())
                .Where(set => set.Count >= 2).ToList();
        return members.GroupBy(m => (m.Shape, m.Content, m.Calls))
            .Where(g => g.Count() >= 2 && g.All(m => ExtractSize.Default.Fits(m.Tokens, m.Statements, m.Template)))
            .Select(g => g.Select(m => (m.Project, m.Symbol)).ToHashSet())
            .ToList();
    }

    private static string CallsOf(JsonElement unit) =>
        unit.TryGetProperty("refs", out var refs) && refs.ValueKind == JsonValueKind.Array
            ? string.Join("|", refs.EnumerateArray()
                .Where(r => r.TryGetProperty("kind", out var k) && k.GetString() == "Calls")
                .Select(r => r.GetProperty("calleeDocId").GetString() ?? "")
                .OrderBy(x => x, StringComparer.Ordinal))
            : "";

    private static string Optional(JsonElement element, string name) =>
        element.TryGetProperty(name, out var item) && item.ValueKind == JsonValueKind.String ? item.GetString() ?? "" : "";

    private static int IntOf(JsonElement element, string name) =>
        element.TryGetProperty(name, out var item) && item.TryGetInt32(out int value) ? value : 0;

    private static bool BoolOf(JsonElement element, string name) =>
        element.TryGetProperty(name, out var item) && item.ValueKind is JsonValueKind.True or JsonValueKind.False && item.GetBoolean();

    private static string Required(JsonElement element, string name) =>
        element.TryGetProperty(name, out var item) && item.GetString() is { Length: > 0 } value
            ? value : throw new InvalidDataException(Strings.Baseline_Missing.With(name));
}
