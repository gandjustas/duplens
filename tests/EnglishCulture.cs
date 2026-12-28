using System.Globalization;
using System.Runtime.CompilerServices;

namespace DupLens.Tests;

/// <summary>The tests check English texts whatever the language of the machine is.</summary>
internal static class EnglishCulture
{
    [ModuleInitializer]
    internal static void Set()
    {
        var english = CultureInfo.GetCultureInfo("en-US");
        CultureInfo.CurrentCulture = CultureInfo.CurrentUICulture = english;
        CultureInfo.DefaultThreadCurrentCulture = CultureInfo.DefaultThreadCurrentUICulture = english;
    }
}
