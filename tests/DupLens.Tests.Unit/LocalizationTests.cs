using System.Buffers;
using System.Collections;
using System.Globalization;
using System.Resources;
using System.Runtime.CompilerServices;
using System.Text.RegularExpressions;
using DupLens.Core;
using DupLens.Reporting;

namespace DupLens.Tests.Unit;

/// <summary>English is the main language, Russian comes from satellite assemblies.</summary>
public sealed partial class LocalizationTests
{
    private static readonly CultureInfo Russian = CultureInfo.GetCultureInfo("ru-RU");
    private static readonly SearchValues<char> Unsafe = SearchValues.Create("\"'`$\\<>&");

    [Test]
    [Arguments("DupLens.Core")]
    [Arguments("DupLens.Reporting")]
    [Arguments("DupLens.Storage")]
    [Arguments("DupLens.Embeddings")]
    [Arguments("DupLens.Cli", "duplens")]
    public async Task RussianTexts_MatchEnglish(string name, string? file = null)
    {
        var resources = new ResourceManager(name + ".Resources.Strings", System.Reflection.Assembly.Load(file ?? name));
        var english = Read(CultureInfo.InvariantCulture);
        var russian = Read(CultureInfo.GetCultureInfo("ru"));
        await Assert.That(russian.Keys.Order(StringComparer.Ordinal).SequenceEqual(english.Keys.Order(StringComparer.Ordinal), StringComparer.Ordinal)).IsTrue();
        foreach (var (key, text) in english)
        {
            await Assert.That(Cyrillic().IsMatch(text)).IsFalse().Because(key);
            await Assert.That(Placeholders(russian[key])).IsEqualTo(Placeholders(text)).Because(key);
            // These stand inside strings of the script.
            if (key.StartsWith("Html_", StringComparison.Ordinal) && key != "Html_File")
                await Assert.That((text + russian[key]).AsSpan().IndexOfAny(Unsafe)).IsEqualTo(-1).Because(key);
        }

        Dictionary<string, string> Read(CultureInfo culture) => resources.GetResourceSet(culture, createIfNotExists: true, tryParents: false)!
            .Cast<DictionaryEntry>().ToDictionary(e => (string)e.Key, e => (string)e.Value!, StringComparer.Ordinal);
        static string Placeholders(string text) => string.Join(' ', Placeholder().Matches(text).Select(m => m.Value).Order(StringComparer.Ordinal));
    }

    [Test]
    [Arguments("ru-RU", null, null, "ru")]
    [Arguments("de-DE", null, null, "en")]
    [Arguments("ru-RU", null, "en", "en")]
    [Arguments("en-US", "ru", "en", "ru")]
    [Arguments("en-US", "fr", "ru", "ru")]
    public async Task Language_TakesTheStrongestSource(string system, string? option, string? variable, string expected) =>
        await Assert.That(Language.Choose(CultureInfo.GetCultureInfo(system), option, variable)).IsEqualTo(expected);

    [Test]
    public async Task Language_IsReadBeforeParsing()
    {
        await Assert.That(Language.FromArguments([".", "--lang", "ru"])).IsEqualTo("ru");
        await Assert.That(Language.FromArguments(["ci", "--lang=en"])).IsEqualTo("en");
        await Assert.That(Language.FromArguments([".", "--lang"])).IsNull();
    }

    [Test]
    public async Task Sources_HaveNoRussianTexts()
    {
        string src = Path.Combine(Path.GetDirectoryName(ThisFile())!, "..", "..", "src");
        var found = Directory.EnumerateFiles(src, "*.cs", SearchOption.AllDirectories)
            .Where(f => !f.Split(Path.DirectorySeparatorChar, '/').Any(part => part is "obj" or "bin")).Where(f => Cyrillic().IsMatch(File.ReadAllText(f))).ToList();
        await Assert.That(found).IsEmpty();

        static string ThisFile([CallerFilePath] string path = "") => path;
    }

    [Test]
    public async Task Reports_SpeakTheLanguageOfTheRun()
    {
        string dir = Path.Combine(Path.GetTempPath(), "duplens-language-" + Guid.NewGuid().ToString("N"));
        var before = CultureInfo.CurrentUICulture;
        try
        {
            CultureInfo.CurrentCulture = CultureInfo.CurrentUICulture = Russian;
            var result = new ScanResult([], 1234, 5, 1, TimeSpan.FromSeconds(1.5), true, "", [],
                [], LoadIssues: [new(LoadIssueKind.UnresolvedReferences, "CS0246", "Lib", LoadIssueCode.Unresolved, 3)]);
            foreach (IReportWriter writer in new IReportWriter[] { new TextReportWriter(), new HtmlReportWriter(), new JsonReportWriter(), new SarifReportWriter() })
                await writer.WriteAsync(result, dir, CancellationToken.None);
            string text = await File.ReadAllTextAsync(Path.Combine(dir, "duplens-report.txt"));
            await Assert.That(text).Contains("методов 1234, файлов 5, проектов 1, за 1,5 с (кэш)");
            await Assert.That(text).Contains("Lib. Не найдены типы или сборки: 3, например: CS0246.");
            string html = await File.ReadAllTextAsync(Path.Combine(dir, "duplens-report.html"));
            await Assert.That(html).Contains("<html lang=\"ru\">").And.Contains("Все категории");
            await Assert.That(Token().IsMatch(html)).IsFalse();
            await Assert.That(await File.ReadAllTextAsync(Path.Combine(dir, "duplens-report.json"))).Contains("\"language\":\"ru\"");
            await Assert.That(await File.ReadAllTextAsync(Path.Combine(dir, "duplens-report.sarif"))).Contains("Точный или переименованный дубликат");
        }
        finally
        {
            CultureInfo.CurrentCulture = CultureInfo.CurrentUICulture = before;
            Directory.Delete(dir, recursive: true);
        }
    }

    [GeneratedRegex(@"\[\[\w+\]\]", RegexOptions.None, matchTimeoutMilliseconds: 10_000)]
    private static partial Regex Token();

    [GeneratedRegex("[А-Яа-яЁё]", RegexOptions.None, matchTimeoutMilliseconds: 10_000)]
    private static partial Regex Cyrillic();

    [GeneratedRegex(@"\{\d[^}]*\}", RegexOptions.None, matchTimeoutMilliseconds: 10_000)]
    private static partial Regex Placeholder();
}
