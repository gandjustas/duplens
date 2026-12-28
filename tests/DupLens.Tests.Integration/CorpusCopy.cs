using DupLens.Cli;
using DupLens.Core;
using TUnit.Core.Interfaces;

namespace DupLens.Tests.Integration;

/// <summary>Every scan starts an MSBuild host process, so do not run as many as there are cores.</summary>
public sealed class MsBuildLimit : IParallelLimit
{
    public int Limit => Math.Clamp(Environment.ProcessorCount / 2, 1, 6);
}

/// <summary>A disposable copy of SampleCorp outside the repository.</summary>
internal sealed class CorpusCopy : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "duplens-corpus-" + Guid.NewGuid().ToString("N"));

    public CorpusCopy()
    {
        CopyDir(Path.Combine(RepoRoot(), "tests", "corpus", "SampleCorp"), _dir);
        // The corpus inherits implicit usings from the repository root; without them types do not bind.
        System.IO.File.WriteAllText(File("Directory.Build.props"),
            "<Project><PropertyGroup><ImplicitUsings>enable</ImplicitUsings><Nullable>enable</Nullable></PropertyGroup></Project>");
    }

    public string Solution => File("SampleCorp.slnx");
    public string Index => File("index.db");
    public string File(string relative) => Path.Combine(_dir, relative);

    public void Write(string relative, string text) => System.IO.File.WriteAllText(File(relative), text);

    public void Edit(string relative, string oldText, string newText)
    {
        string text = System.IO.File.ReadAllText(File(relative));
        if (!text.Contains(oldText, StringComparison.Ordinal)) throw new InvalidOperationException($"'{oldText}' not found in {relative}");
        System.IO.File.WriteAllText(File(relative), text.Replace(oldText, newText, StringComparison.Ordinal));
    }

    public void AddProject(string name, string source)
    {
        Directory.CreateDirectory(File($"src/{name}"));
        System.IO.File.Copy(File("src/SampleCorp.Core/SampleCorp.Core.csproj"), File($"src/{name}/{name}.csproj"));
        System.IO.File.WriteAllText(File($"src/{name}/Code.cs"), source);
        Edit("SampleCorp.slnx", "</Solution>", $"<Project Path=\"src/{name}/{name}.csproj\" /></Solution>");
    }

    public async Task RestoreAsync()
    {
        using var restore = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("dotnet", ["restore", Solution, "-v", "q", "-nodeReuse:false"]) { WorkingDirectory = _dir })!;
        await restore.WaitForExitAsync();
        if (restore.ExitCode != 0) throw new InvalidOperationException("dotnet restore failed");
    }

    /// <summary>Runs "duplens" in-process on this copy and returns its exit code.</summary>
    public Task<int> ScanAsync(params string[] args) =>
        CliApp.RunAsync(["scan", Solution, "--index", Index, "--format", "json", "--out", File("out"), .. args.Contains("--tests", StringComparer.Ordinal) ? args : ["--tests", "separate", .. args]]);

    public Task<ScanResult> ScanCoreAsync(ScanOptions options, bool cached) => Task.Run(async () =>
    {
        if (cached) await SettleAsync();
        using var cache = cached ? new Storage.SqliteUnitCache(Index) : null;
        IUnitSource source = new Roslyn.RoslynUnitSource();
        if (cache is not null) source = new Storage.CachedUnitSource(source, cache, Roslyn.ShapeNormalizer.Version);
        return await new Scanner(source).RunAsync(options, CancellationToken.None);
    });

    /// <summary>A file written right before a scan passes for one edited during it, and the result is not reused.</summary>
    public static Task SettleAsync() => Task.Delay(100);

    private static string RepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !System.IO.File.Exists(Path.Combine(dir.FullName, "DupLens.slnx")))
            dir = dir.Parent;
        return dir?.FullName ?? throw new InvalidOperationException("Repo root not found.");
    }

    private static void CopyDir(string src, string dst)
    {
        Directory.CreateDirectory(dst);
        foreach (string f in Directory.GetFiles(src)) System.IO.File.Copy(f, Path.Combine(dst, Path.GetFileName(f)));
        foreach (string d in Directory.GetDirectories(src))
            if (Path.GetFileName(d) is not ("obj" or "bin" or ".duplens")) CopyDir(d, Path.Combine(dst, Path.GetFileName(d)));
    }

    public void Dispose()
    {
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        try { Directory.Delete(_dir, recursive: true); } catch { /* best effort */ }
    }
}
