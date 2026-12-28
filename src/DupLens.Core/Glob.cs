using System.Text;
using System.Text.RegularExpressions;

namespace DupLens.Core;

/// <summary>Minimal glob matcher: **/ (any number of whole folders), ** (any incl. /), * (within segment), ? (one char).</summary>
public static class Glob
{
    public static bool IsMatch(string path, string pattern)
    {
        path = path.Replace('\\', '/');
        pattern = pattern.Replace('\\', '/');
        var rx = new StringBuilder("^");
        for (int i = 0; i < pattern.Length; i++)
        {
            char c = pattern[i];
            if (c == '*')
            {
                if (i + 1 < pattern.Length && pattern[i + 1] == '*')
                {
                    bool wholeFolders = i == 0 || pattern[i - 1] == '/';
                    i++;
                    if (wholeFolders && i + 1 < pattern.Length && pattern[i + 1] == '/')
                    {
                        rx.Append("(?:.*/)?"); // also zero folders, but never a part of a folder name
                        i++;
                    }
                    else rx.Append(".*");
                }
                else rx.Append("[^/]*");
            }
            else if (c == '?') rx.Append("[^/]");
            else rx.Append(Regex.Escape(c.ToString()));
        }
        rx.Append('$');
        return Regex.IsMatch(path, rx.ToString(), RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));
    }

    public static bool IsMatchAny(string path, IEnumerable<string>? patterns) =>
        patterns is not null && patterns.Any(p => IsMatch(path, p));

    public static readonly string[] DefaultExcludes =
    [
        "**/obj/**", "**/bin/**", "**/.git/**", "**/.vs/**", "**/node_modules/**", "**/packages/**",
        "**/*.g.cs", "**/*.g.*.cs", "**/*.Designer.cs", "**/*.AssemblyInfo.cs", "**/*.AssemblyAttributes.cs",
    ];
}
