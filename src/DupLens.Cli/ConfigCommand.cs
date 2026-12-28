using System.CommandLine;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using DupLens.Core;

namespace DupLens.Cli;

/// <summary>"duplens config": writes duplens.json with the defaults, or checks the one that is there and shows what is in effect.</summary>
internal static class ConfigCommand
{
    private const string Schema = "https://raw.githubusercontent.com/gandjustas/duplens/main/docs/duplens.schema.json";

    private static readonly JsonSerializerOptions Readable = new() { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    public static Command Build()
    {
        var path = new Argument<string>("path") { DefaultValueFactory = _ => ".", Description = Strings.Option_ConfigPath };
        var command = new Command("config", Strings.Command_Config) { path };
        command.SetAction((parsed, ct) => CliApp.GuardAsync(async _ =>
        {
            string folder = CliApp.FolderOf(parsed.GetValue(path)!);
            if (!Directory.Exists(folder)) throw new DirectoryNotFoundException(Strings.Config_NoFolder.With(folder));
            string file = Path.Combine(folder, Configuration.DefaultFileName);
            if (File.Exists(file)) return Show(folder, file);
            await File.WriteAllTextAsync(file, Template(), new UTF8Encoding(false), ct);
            Console.WriteLine(Strings.Config_Created.With(file));
            return CliApp.Clean;
        }, ct));
        return command;
    }

    private static int Show(string folder, string file)
    {
        var layers = LayeredSettings.Build(ScanCommandLine.DefaultsFor(folder), file, new Dictionary<string, (string, IReadOnlyList<string>)>(StringComparer.Ordinal));
        CliApp.Notify(layers.Notices);
        Console.WriteLine(Strings.Config_Valid.With(file));
        var rows = layers.Settings.Select(s => (Key: s.Key.Display, Value: Shown(s, folder), Source: s.Source ?? Strings.Config_Default)).ToList();
        int key = rows.Max(r => r.Key.Length), value = Math.Min(48, rows.Max(r => r.Value.Length));
        foreach (var row in rows)
            Console.WriteLine($"  {row.Key.PadRight(key)}  {row.Value.PadRight(value)}  {row.Source}");
        return CliApp.Clean;
    }

    private static string Shown(EffectiveSetting setting, string folder)
    {
        string text = string.Join(", ", setting.Values);
        if (Path.IsPathRooted(text) && text.StartsWith(folder, StringComparison.OrdinalIgnoreCase)) return Path.GetRelativePath(folder, text).Replace('\\', '/');
        return (Nullable.GetUnderlyingType(setting.Key.Type) ?? setting.Key.Type) == typeof(bool) ? text.ToLowerInvariant() : text;
    }

    /// <summary>The settings a project usually changes. The rest are in the documentation and in the schema.</summary>
    private static string Template()
    {
        var defaults = ScanCommandLine.DefaultsFor(".");
        var text = new StringBuilder().Append("{\n");
        text.Append("  \"$schema\": ").Append(Quote(Schema)).Append(",\n");
        Add("tests", Strings.Option_Tests);
        Add("exclude", Strings.Option_Exclude);
        Add("minTokens", Strings.Option_MinTokens);
        Add("minStatements", Strings.Option_MinStatements);
        Add("format", Strings.Option_Format);
        text.Append("\n  // ").Append(Strings.Command_Ci).Append("\n  \"ci\": {\n");
        Add("ci:failOn", Strings.Option_FailOn, "    ");
        Add("ci:minTokens", Strings.Option_CiMinTokens, "    ");
        Add("ci:minStatements", Strings.Option_CiMinStatements, "    ");
        Add("ci:format", Strings.Option_Format, "    ", last: true);
        return text.Append("  }\n}\n").ToString();

        void Add(string name, string about, string indent = "  ", bool last = false)
        {
            var key = SettingKey.Find(name)!;
            string value = defaults.GetValueOrDefault(name) ?? "";
            text.Append('\n').Append(indent).Append("// ").Append(about).Append('\n').Append(indent).Append(Quote(name.Split(':')[^1])).Append(": ")
                .Append(key.IsList ? "[" + string.Join(", ", value.Split(',', StringSplitOptions.RemoveEmptyEntries).Select(Quote)) + "]"
                    : key.Type == typeof(string) ? Quote(value) : value)
                .Append(last ? "\n" : ",\n");
        }

        static string Quote(string value) => JsonSerializer.Serialize(value, Readable);
    }
}
