using System.Globalization;

namespace DupLens.Core;

public static class TextTemplate
{
    /// <summary>Fills a text from the resources in the culture of the run.</summary>
    public static string With(this string template, params ReadOnlySpan<object?> values) => string.Format(CultureInfo.CurrentCulture, template, values);
}
