using System.Diagnostics;
using System.Text;

namespace DupLens.History;

internal sealed record FileChange(string Before, string After, string Path);
internal sealed record Commit(string Sha, string Parent, string Date, string Subject, List<FileChange> Files);

/// <summary>Read-only access to a local clone.</summary>
internal sealed class Repository(string path) : IDisposable
{
    private readonly ThreadLocal<Process> _blobs = new(() => Start(path, "cat-file --batch", input: true), trackAllValues: true);

    public string Run(string arguments)
    {
        using var git = Start(path, arguments, input: false);
        string output = git.StandardOutput.ReadToEnd();
        git.WaitForExit();
        return git.ExitCode == 0 ? output : throw new InvalidOperationException("git " + arguments);
    }

    public List<Commit> Commits()
    {
        var commits = new List<Commit>();
        foreach (string line in Run("log --no-merges --raw --no-abbrev --no-renames --format=@%H|%P|%as|%s -- *.cs").Split('\n'))
        {
            if (line.StartsWith('@') && line[1..].Split('|', 4) is [var sha, var parents, var date, var subject])
                commits.Add(new Commit(sha, parents.Split(' ')[0], date, subject, []));
            else if (line.StartsWith(':') && line.Split('\t') is [var status, var file] && status.Split(' ') is [_, _, var before, var after, _])
                commits[^1].Files.Add(new FileChange(before, after, file));
        }
        return commits;
    }

    /// <summary>Paths and blobs of a tree that match the predicate.</summary>
    public List<(string Path, string Blob)> Files(string commit, Func<string, bool> include) =>
        [.. Run($"ls-tree -r {commit}").Split('\n').Where(l => l.Length > 0).Select(l => l.Split('\t'))
            .Where(p => include(p[1])).Select(p => (p[1], p[0].Split(' ')[2]))];

    public string Blob(string id)
    {
        if (id.All(c => c == '0')) return "";
        var git = _blobs.Value!;
        git.StandardInput.Write(id + "\n");
        git.StandardInput.Flush();
        var stream = git.StandardOutput.BaseStream;
        var header = new StringBuilder();
        for (int b = stream.ReadByte(); b != '\n'; b = stream.ReadByte())
            header.Append(b >= 0 ? (char)b : throw new EndOfStreamException(id));
        var content = new byte[int.Parse(header.ToString().Split(' ')[2], System.Globalization.CultureInfo.InvariantCulture) + 1];
        stream.ReadExactly(content);
        return Encoding.UTF8.GetString(content, 0, content.Length - 1).TrimStart('\uFEFF');
    }

    public void Dispose()
    {
        foreach (var git in _blobs.Values)
        {
            git.StandardInput.Close();
            git.WaitForExit();
            git.Dispose();
        }
        _blobs.Dispose();
    }

    private static Process Start(string path, string arguments, bool input) => Process.Start(new ProcessStartInfo("git", $"-C \"{path}\" {arguments}")
    {
        UseShellExecute = false, RedirectStandardInput = input, RedirectStandardOutput = true, StandardOutputEncoding = Encoding.UTF8,
    })!;
}
