namespace DupLens.Cli;

/// <summary>.duplens next to the solution: the index and the reports. It ignores itself in git.</summary>
public static class StateFolder
{
    public const string Name = ".duplens";

    /// <summary>Creates .duplens/.gitignore when the path is inside such a folder.</summary>
    public static void Prepare(string path)
    {
        for (string? folder = Path.GetFullPath(path); folder is not null; folder = Path.GetDirectoryName(folder))
        {
            if (!Path.GetFileName(folder).Equals(Name, StringComparison.OrdinalIgnoreCase)) continue;
            Directory.CreateDirectory(folder);
            string ignore = Path.Combine(folder, ".gitignore");
            if (!File.Exists(ignore)) File.WriteAllText(ignore, "*\n");
            return;
        }
    }
}
