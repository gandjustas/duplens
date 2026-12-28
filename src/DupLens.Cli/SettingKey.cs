using System.Reflection;
using System.Text.Json;
using DupLens.Core;

namespace DupLens.Cli;

/// <summary>One setting: a property of <see cref="DupLensConfig"/> named as in configuration ("ci:failOn").</summary>
public sealed record SettingKey(string Name, Type Type)
{
    public const string VariablePrefix = "DUPLENS_";

    public static readonly IReadOnlyList<SettingKey> All = [.. Of(typeof(DupLensConfig), "")];

    public bool IsList => Type == typeof(string[]);

    /// <summary>As written in a document: "ci.failOn".</summary>
    public string Display => Name.Replace(':', '.');

    public string Variable => VariablePrefix + Name.Replace(":", "__", StringComparison.Ordinal).ToUpperInvariant();

    public static SettingKey? Find(string name) => All.FirstOrDefault(k => k.Name.Equals(name, StringComparison.OrdinalIgnoreCase));

    /// <summary>"ci" and "detection".</summary>
    public static bool IsSection(string name) => All.Any(k => k.Name.StartsWith(name + ":", StringComparison.OrdinalIgnoreCase));

    /// <summary>The closest key for a misspelled one.</summary>
    public static SettingKey? Suggest(string name) =>
        All.Select(key => (key, distance: Distance(name.ToUpperInvariant(), key.Name.ToUpperInvariant())))
            .Where(x => x.distance <= Math.Max(2, name.Length / 3)).OrderBy(x => x.distance).Select(x => x.key).FirstOrDefault();

    private static IEnumerable<SettingKey> Of(Type type, string prefix) =>
        type.GetProperties(BindingFlags.Public | BindingFlags.Instance).SelectMany(p =>
        {
            string name = prefix + JsonNamingPolicy.CamelCase.ConvertName(p.Name);
            return p.PropertyType == typeof(CiConfig) || p.PropertyType == typeof(DetectionOverrides) ? Of(p.PropertyType, name + ":") : [new SettingKey(name, p.PropertyType)];
        });

    private static int Distance(string a, string b)
    {
        var row = Enumerable.Range(0, b.Length + 1).ToArray();
        for (int i = 1; i <= a.Length; i++)
        {
            int diagonal = row[0];
            row[0] = i;
            for (int j = 1; j <= b.Length; j++)
            {
                int above = row[j];
                row[j] = Math.Min(Math.Min(row[j], row[j - 1]) + 1, diagonal + (a[i - 1] == b[j - 1] ? 0 : 1));
                diagonal = above;
            }
        }
        return row[^1];
    }
}
