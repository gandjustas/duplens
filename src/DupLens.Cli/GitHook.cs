using System.Diagnostics;
using System.Text;
using DupLens.Core;

namespace DupLens.Cli;

/// <summary>A block in the pre-commit hook that runs "duplens ci". The rest of the hook belongs to somebody else and stays as it is.</summary>
internal static class GitHook
{
    private const string Begin = "# >>> duplens", End = "# <<< duplens";

    public static async Task<int> ChangeAsync(string path, bool remove, CancellationToken ct)
    {
        string target = Path.GetFullPath(path);
        string folder = CliApp.FolderOf(path);
        if (!Directory.Exists(folder)) throw new DirectoryNotFoundException(Strings.Config_NoFolder.With(folder));
        if (await GitAsync(folder, ct, "rev-parse", "--show-toplevel") is not { } root ||
            await GitAsync(folder, ct, "rev-parse", "--git-path", "hooks") is not { } hooks ||
            await GitAsync(folder, ct, "rev-parse", "--git-common-dir") is not { } common)
        {
            Console.WriteLine(Strings.Hook_NoGit.With(folder));
            return CliApp.Clean;
        }

        hooks = Path.GetFullPath(hooks, folder);
        string block = Block(Path.GetRelativePath(Path.GetFullPath(root), target).Replace('\\', '/'));
        // A shared hooks folder (core.hooksPath) serves every repository of the user.
        if (!IsInside(hooks, Path.GetFullPath(root)) && !IsInside(hooks, Path.GetFullPath(common, folder)))
            throw new InvalidOperationException(Strings.Hook_Foreign.With(hooks) + Environment.NewLine + block);

        string file = Path.Combine(hooks, "pre-commit");
        string? before = File.Exists(file) ? await File.ReadAllTextAsync(file, ct) : null;
        string? after = remove ? Without(before) : With(before, block) ?? throw new InvalidOperationException(Strings.Hook_NotShell.With(file) + Environment.NewLine + block);
        if (after == before)
        {
            Console.WriteLine((remove ? Strings.Hook_Absent : Strings.Hook_Unchanged).With(file));
            return CliApp.Clean;
        }
        if (after is null) File.Delete(file);
        else
        {
            Directory.CreateDirectory(hooks);
            await File.WriteAllTextAsync(file, after, new UTF8Encoding(false), ct);
            if (!OperatingSystem.IsWindows())
                File.SetUnixFileMode(file, File.GetUnixFileMode(file) | UnixFileMode.UserExecute | UnixFileMode.GroupExecute | UnixFileMode.OtherExecute);
        }
        Console.WriteLine((remove ? Strings.Hook_Removed : Strings.Hook_Installed).With(file));
        return CliApp.Clean;
    }

    /// <summary>Hooks run in the root of the repository. The tool may be global or come from the manifest of the repository.</summary>
    internal static string Block(string target)
    {
        string quoted = "'" + target.Replace("'", "'\\''", StringComparison.Ordinal) + "'";
        return $"""
            {Begin}
            if command -v duplens >/dev/null 2>&1; then
              duplens ci {quoted} || exit 1
            elif grep -qi '"duplens"' .config/dotnet-tools.json dotnet-tools.json 2>/dev/null; then
              dotnet tool run duplens ci {quoted} || exit 1
            else
              echo 'duplens is not installed, duplicates are not checked: dotnet tool install --global DupLens' >&2
            fi
            {End}

            """.ReplaceLineEndings("\n");
    }

    /// <summary>The block stands right after the first line: a hook may end with exit or exec. Null when the hook is not a shell script.</summary>
    internal static string? With(string? hook, string block)
    {
        string? rest = Without(hook);
        if (rest is null) return "#!/bin/sh\n" + block;
        if (!rest.StartsWith("#!", StringComparison.Ordinal)) return block + rest; // git runs such a hook with sh
        int end = rest.IndexOf('\n', StringComparison.Ordinal);
        string first = end < 0 ? rest + "\n" : rest[..(end + 1)];
        return Interpreter(first) is "sh" or "bash" or "dash" or "ash" or "ksh" or "zsh"
            ? first + block + (end < 0 ? "" : rest[(end + 1)..]) : null;
    }

    /// <summary>"bash" for "#!/bin/bash -e" and for "#!/usr/bin/env -S bash -e".</summary>
    private static string? Interpreter(string shebang)
    {
        var words = shebang[2..].Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries).Select(NameOf).ToList();
        return words.FirstOrDefault() == "env" ? words.Skip(1).FirstOrDefault(w => !w.StartsWith('-') && !w.Contains('=', StringComparison.Ordinal)) : words.FirstOrDefault();

        static string NameOf(string word)
        {
            string name = word[(word.LastIndexOfAny(['/', '\\']) + 1)..];
            return name.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) ? name[..^4] : name;
        }
    }

    /// <summary>The hook without the block; null when nothing else is in it.</summary>
    internal static string? Without(string? hook)
    {
        if (hook is null) return null;
        int begin = hook.IndexOf(Begin, StringComparison.Ordinal), end = begin < 0 ? -1 : hook.IndexOf(End, begin, StringComparison.Ordinal);
        if (end < 0) return hook;
        int next = hook.IndexOf('\n', end);
        string rest = hook[..begin] + (next < 0 ? "" : hook[(next + 1)..]);
        return rest.Trim() is "" or "#!/bin/sh" ? null : rest;
    }

    private static bool IsInside(string path, string folder) =>
        !Path.GetRelativePath(folder, path).StartsWith("..", StringComparison.Ordinal) && !Path.IsPathRooted(Path.GetRelativePath(folder, path));

    private static async Task<string?> GitAsync(string folder, CancellationToken ct, params string[] args)
    {
        try
        {
            return (await GitInfo.RunAsync(new ProcessStartInfo("git", args) { WorkingDirectory = folder, StandardOutputEncoding = Encoding.UTF8 }, TimeSpan.FromSeconds(30), ct))?.Trim();
        }
        catch (System.ComponentModel.Win32Exception) // no git
        {
            return null;
        }
    }
}
