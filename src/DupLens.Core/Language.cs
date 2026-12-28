using System.Globalization;

namespace DupLens.Core;

/// <summary>Language of texts and number formats of one run: English, or Russian where it is asked for or is the language of the system.</summary>
public static class Language
{
    public const string English = "en", Russian = "ru";

    private static readonly CultureInfo SystemUi = CultureInfo.CurrentUICulture, SystemFormats = CultureInfo.CurrentCulture;

    public static bool IsKnown(string name) => name is English or Russian;

    /// <summary>The first known of the names, from the strongest source to the weakest, otherwise the language of the system.</summary>
    public static string Choose(CultureInfo system, params ReadOnlySpan<string?> names)
    {
        foreach (string? name in names)
            if (name is not null && IsKnown(name)) return name;
        return string.Equals(system.TwoLetterISOLanguageName, Russian, StringComparison.Ordinal) ? Russian : English;
    }

    /// <summary>Switches the process. Formats of the system stay when they belong to the chosen language.</summary>
    public static void Use(params ReadOnlySpan<string?> names)
    {
        string language = Choose(SystemUi, names);
        CultureInfo texts;
        try
        {
            texts = CultureInfo.GetCultureInfo(language == Russian ? "ru-RU" : "en-US");
        }
        catch (CultureNotFoundException) // globalization is switched off on this machine, only the neutral texts are left
        {
            return;
        }
        var formats = string.Equals(SystemFormats.TwoLetterISOLanguageName, language, StringComparison.Ordinal) ? SystemFormats : texts;
        CultureInfo.CurrentUICulture = CultureInfo.DefaultThreadCurrentUICulture = texts;
        CultureInfo.CurrentCulture = CultureInfo.DefaultThreadCurrentCulture = formats;
    }

    /// <summary>Value of --lang before the command line is parsed: help and errors of parsing need the language already.</summary>
    public static string? FromArguments(IReadOnlyList<string> args)
    {
        for (int i = 0; i < args.Count; i++)
        {
            if (args[i].StartsWith("--lang=", StringComparison.Ordinal) || args[i].StartsWith("--lang:", StringComparison.Ordinal)) return args[i][7..];
            if (args[i] is "--lang" && i + 1 < args.Count) return args[i + 1];
        }
        return null;
    }
}
