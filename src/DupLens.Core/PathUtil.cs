namespace DupLens.Core;

/// <summary>Shared path display helpers for reports.</summary>
public static class PathUtil
{
    /// <summary>Last two path segments (dir/file) for compact report display.</summary>
    public static string Shorten(string path)
    {
        var parts = path.Replace('\\', '/').Split('/');
        return parts.Length >= 2 ? string.Join('/', parts[^2..]) : path;
    }
}
