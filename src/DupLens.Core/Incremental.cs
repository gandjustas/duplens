namespace DupLens.Core;

/// <summary>Per-project metadata for incremental caching (§9): source-file content hashes + references,
/// gathered without compiling. BuildContext covers what changes binding without touching a source file:
/// preprocessor symbols, language version, compiler options and referenced assemblies. The semantic key is derived from these plus dependency public-API hashes.</summary>
public sealed record ProjectMetadata(
    string Name,
    string FilePath,
    string Tfm,
    bool IsTestByName,
    IReadOnlyList<string> ProjectReferences,
    IReadOnlyDictionary<string, string> FileHashes,
    IReadOnlyList<string> LinkedSourceDirs,
    string BuildContext = "");

/// <summary>Extracted units of one project plus its public-API hash (propagates to dependents' semantic key).</summary>
public sealed record ProjectUnits(
    string Name,
    string Tfm,
    bool IsTest,
    string PublicApiHash,
    IReadOnlyList<ExtractedUnit> Units,
    int FilesAnalyzed = 0,
    IReadOnlyList<LoadIssue>? LoadIssues = null);

/// <summary>An opened solution before any compilation: projects plus problems met while opening it.</summary>
public sealed record SolutionMetadata(
    IReadOnlyList<ProjectMetadata> Projects,
    IReadOnlyList<LoadIssue> LoadIssues,
    IReadOnlyList<string> LoadDiagnostics,
    IReadOnlyList<string>? LoadInputs = null,
    IReadOnlyList<string>? BuildOutputs = null);

/// <summary>A unit source supporting per-project incremental extraction (§9 two-level invalidation).
/// GetMetadataAsync opens the solution and keeps it alive; ExtractProjectAsync compiles one project on
/// demand; Dispose releases the workspace. Implementations live in the Roslyn layer.</summary>
public interface IIncrementalSource : IUnitSource, IDisposable
{
    Task<SolutionMetadata> GetMetadataAsync(ScanOptions opts, CancellationToken ct);
    Task<ProjectUnits> ExtractProjectAsync(string projectName, ScanOptions opts, CancellationToken ct);
}

/// <summary>Helpers for the two-level semantic key (§9).</summary>
public static class SemanticKey
{
    /// <summary>semantic_key = H(sorted file content hashes + build context + sorted dependency public-API hashes).
    /// Editing internals of a library leaves its public-API hash unchanged, so dependents stay cached;
    /// editing public API changes the hash and invalidates dependents (project granularity, v1).</summary>
    public static string Compute(ProjectMetadata meta, IReadOnlyDictionary<string, string> depPublicApiHashes)
    {
        using var sha = System.Security.Cryptography.IncrementalHash.CreateHash(System.Security.Cryptography.HashAlgorithmName.SHA256);
        void Add(string s) => sha.AppendData(System.Text.Encoding.UTF8.GetBytes(s + "\n"));
        Add("files");
        foreach (var kv in meta.FileHashes.OrderBy(k => k.Key, StringComparer.Ordinal))
            Add(kv.Key + "=" + kv.Value);
        Add("context=" + meta.BuildContext);
        Add("deps");
        foreach (var dep in meta.ProjectReferences.OrderBy(x => x, StringComparer.OrdinalIgnoreCase))
            Add(dep + "=" + (depPublicApiHashes.TryGetValue(dep, out var h) ? h : ""));
        return Convert.ToHexString(sha.GetHashAndReset());
    }
}
