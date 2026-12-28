using System.Globalization;
using DupLens.Core;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.FileProviders.Physical;

namespace DupLens.Cli;

/// <summary>A setting in effect. A list has several values, a value nobody set is absent.</summary>
/// <param name="Source">"duplens.json", a variable, an option, or null for a default.</param>
public sealed record EffectiveSetting(SettingKey Key, IReadOnlyList<string> Values, string? Source);

/// <summary>Settings of one run from all sources, the weakest first: defaults, duplens.json, variables DUPLENS_*, the command line.
/// ConfigurationBuilder reads them; two of its habits are replaced here. It merges lists item by item, while a list is
/// taken whole from the strongest source that has it. It also ignores unknown keys and does not say where a wrong value is.</summary>
public sealed class LayeredSettings
{
    private static readonly string[] Paths = ["out", "index", "baseline", "ci:baseline"];

    public required DupLensConfig Config { get; init; }
    public required IReadOnlyList<EffectiveSetting> Settings { get; init; }
    public required IReadOnlyList<string> Notices { get; init; }

    public bool IsSet(string key) => Settings.Any(s => s.Key.Name == key && s.Source is not null);

    /// <param name="commandLine">Only options that are really given, with the option to name in messages.</param>
    /// <exception cref="ConfigurationException">Unreadable file, unknown keys in it, or wrong values; all of them at once.</exception>
    public static LayeredSettings Build(IReadOnlyDictionary<string, string?> defaults, string? file, IReadOnlyDictionary<string, (string Option, IReadOnlyList<string> Values)> commandLine)
    {
        var root = Read(defaults, file, commandLine);
        try
        {
            var providers = root.Providers.ToList();
            var problems = new List<string>();
            var notices = new List<string>();
            if (file is not null)
                problems.AddRange(Unknown(providers[1]).Select(key => Strings.Config_Unknown.With(key.Replace(':', '.'), Path.GetFileName(file), Suggestion(key, k => k.Display))));
            var variables = providers[^2];
            notices.AddRange(Unknown(variables).Select(key => Strings.Config_UnknownVariable.With(
                SettingKey.VariablePrefix + key.Replace(":", "__", StringComparison.Ordinal), Suggestion(key, k => k.Variable))));

            var settings = new List<EffectiveSetting>();
            foreach (var key in SettingKey.All)
                for (int i = providers.Count - 1; i >= 0; i--)
                {
                    if (ValuesOf(providers[i], key, emptyIsUnset: i == providers.Count - 2) is not { } values) continue;
                    string? source = i == 0 ? null : providers[i] == variables ? key.Variable : i == providers.Count - 1 ? commandLine[key.Name].Option : Path.GetFileName(file);
                    if (Paths.Contains(key.Name, StringComparer.Ordinal))
                        values = [.. values.Select(v => Path.GetFullPath(v, i == 1 && file is not null ? Path.GetDirectoryName(Path.GetFullPath(file))! : Environment.CurrentDirectory))];
                    settings.Add(new EffectiveSetting(key, values, source));
                    break;
                }

            var effective = new ConfigurationBuilder().AddInMemoryCollection(settings.SelectMany(s => s.Key.IsList && s.Values.Count > 0
                ? s.Values.Select((v, i) => KeyValuePair.Create(s.Key.Name + ":" + i.ToString(CultureInfo.InvariantCulture), (string?)v))
                : [KeyValuePair.Create(s.Key.Name, (string?)(s.Values.Count > 0 ? s.Values[0] : ""))])).Build(); // "" is an empty list
            foreach (var s in settings.Where(s => !s.Key.IsList && !Converts(effective, s.Key)))
                problems.Add(Strings.Config_WrongType.With(s.Key.Display, s.Values[0],
                    (Nullable.GetUnderlyingType(s.Key.Type) ?? s.Key.Type) == typeof(bool) ? "true | false" : Strings.Config_Number, s.Source));
            var config = new DupLensConfig();
            if (problems.Count == 0)
            {
                config = effective.Get<DupLensConfig>() ?? config;
                problems.AddRange(Configuration.Validate(config).Select(p =>
                    settings.FirstOrDefault(s => s.Key.Name == p.Key)?.Source is { } source ? $"{source}: {p.Problem}" : p.Problem));
            }
            if (problems.Count > 0) throw new ConfigurationException(string.Join(Environment.NewLine, problems));
            return new LayeredSettings { Config = config, Settings = settings, Notices = notices };
        }
        finally
        {
            (root as IDisposable)?.Dispose();
        }
    }

    private static IConfigurationRoot Read(IReadOnlyDictionary<string, string?> defaults, string? file,
        IReadOnlyDictionary<string, (string Option, IReadOnlyList<string> Values)> commandLine)
    {
        try
        {
            var builder = new ConfigurationBuilder().AddInMemoryCollection(defaults);
            if (file is not null)
            {
                string full = Path.GetFullPath(file);
                builder.AddJsonFile(new PhysicalFileProvider(Path.GetDirectoryName(full)!, ExclusionFilters.None), Path.GetFileName(full), optional: false, reloadOnChange: false);
            }
            return builder.AddEnvironmentVariables(SettingKey.VariablePrefix)
                .AddInMemoryCollection(commandLine.SelectMany(o => SettingKey.Find(o.Key)!.IsList
                    ? o.Value.Values.Select((v, i) => KeyValuePair.Create(o.Key + ":" + i.ToString(CultureInfo.InvariantCulture), (string?)v))
                    : [KeyValuePair.Create(o.Key, (string?)o.Value.Values[0])]))
                .Build();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException or FormatException)
        {
            throw new ConfigurationException(Strings.Config_Unreadable.With(file, ex.GetBaseException().Message), ex);
        }
    }

    /// <summary>Null when the source does not set the key. A list may be one string with commas.</summary>
    private static List<string>? ValuesOf(IConfigurationProvider provider, SettingKey key, bool emptyIsUnset)
    {
        bool has = provider.TryGet(key.Name, out string? value) && value is not null && !(emptyIsUnset && value.Length == 0);
        if (!key.IsList) return has ? [value!] : null;
        var items = provider.GetChildKeys([], key.Name).Distinct(StringComparer.OrdinalIgnoreCase)
            .Select(child => provider.TryGet(key.Name + ":" + child, out string? item) ? item : null).OfType<string>().ToList();
        if (items.Count == 0 && !has) return null;
        return [.. (items.Count > 0 ? items : [value!]).SelectMany(v => v.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries))];
    }

    private static IEnumerable<string> Unknown(IConfigurationProvider provider, string? parent = null)
    {
        foreach (string child in provider.GetChildKeys([], parent).Distinct(StringComparer.OrdinalIgnoreCase))
        {
            string name = parent is null ? child : parent + ":" + child;
            if (name == "$schema") continue;
            bool isLeaf = provider.TryGet(name, out string? value);
            if (SettingKey.Find(name) is { } key)
            {
                foreach (string item in key.IsList ? [] : Unknown(provider, name)) yield return item;
                continue;
            }
            bool isSection = SettingKey.All.Any(k => k.Name.StartsWith(name + ":", StringComparison.OrdinalIgnoreCase));
            if (isLeaf && !(isSection && string.IsNullOrEmpty(value))) yield return name;
            foreach (string item in Unknown(provider, name)) yield return item;
        }
    }

    private static string Suggestion(string key, Func<SettingKey, string> display) =>
        SettingKey.Suggest(key) is { } near ? Strings.Config_DidYouMean.With(display(near)) : "";

    private static bool Converts(IConfiguration configuration, SettingKey key)
    {
        try
        {
            return configuration.GetSection(key.Name).Get(key.Type) is not null;
        }
        catch (InvalidOperationException)
        {
            return false;
        }
    }
}
