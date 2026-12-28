using System.Text.Json;

namespace DupLens.Core;

/// <summary>The file a scan works on. A folder stands for the only solution or project in it.</summary>
public static class SolutionPath
{
    private static readonly string[] Extensions = [".sln", ".slnx", ".slnf", ".csproj"];

    public static string Resolve(string input)
    {
        string full = Path.GetFullPath(input);
        if (File.Exists(full)) return full;
        if (!Directory.Exists(full))
            throw new FileNotFoundException(Strings.Path_NotFound.With(full));

        var candidates = Directory.EnumerateFiles(full).Where(f => Extensions.Contains(Path.GetExtension(f), StringComparer.OrdinalIgnoreCase))
            .Order(StringComparer.OrdinalIgnoreCase).ToList();
        if (candidates.Count == 1) return candidates[0];
        throw new InvalidOperationException(
            candidates.Count == 0
                ? Strings.Path_NoSolution.With(full)
                : Strings.Path_Several.With(full, string.Join(", ", candidates.Select(Path.GetFileName))));
    }

    /// <summary>A solution filter (.slnf) stands for its solution and a list of projects in it.</summary>
    public static (string Solution, IReadOnlyList<string>? Projects) OpenFilter(string path)
    {
        if (!Path.GetExtension(path).Equals(".slnf", StringComparison.OrdinalIgnoreCase)) return (path, null);
        try
        {
            using var doc = JsonDocument.Parse(File.ReadAllText(path), new JsonDocumentOptions { CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true });
            var filter = doc.RootElement.GetProperty("solution");
            string solution = Full(Path.GetDirectoryName(path)!, filter.GetProperty("path").GetString()!);
            if (!File.Exists(solution)) throw new FileNotFoundException(Strings.Path_NotFound.With(solution));
            string folder = Path.GetDirectoryName(solution)!;
            return (solution, filter.GetProperty("projects").EnumerateArray().Select(p => Full(folder, p.GetString()!)).ToList());
        }
        catch (Exception ex) when (ex is JsonException or KeyNotFoundException or InvalidOperationException)
        {
            throw new InvalidDataException(Strings.Path_BadFilter.With(path, ex.Message), ex);
        }

        static string Full(string folder, string relative) => Path.GetFullPath(Path.Combine(folder, relative.Replace('\\', '/')));
    }
}
