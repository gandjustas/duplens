using System.Text.Json;
using DupLens.Core;

namespace DupLens.Storage;

/// <summary>Cache decorator with two-level invalidation (§9).
///  - Fast path: whole-solution fingerprint match → serve all units from SQLite, no MSBuild at all.
///  - Incremental path (something changed): open the solution, reuse unchanged projects' cached units
///    (semantic key = file hashes + dependency public-API hashes), compile/extract only changed projects.
/// A deleted package breaks a load and a restore repairs it without a change in sources and projects, so the key also
/// covers what the load depends on (<see cref="LoadState"/>).</summary>
public sealed class CachedUnitSource(IUnitSource inner, SqliteUnitCache cache, string normalizerVersion)
    : IUnitSource, IDisposable
{
    public async Task<UnitBatch> ExtractAsync(ScanOptions options, CancellationToken ct)
    {
        var started = DateTime.UtcNow.AddMilliseconds(-50); // file times come from a coarser clock and may lag behind
        var notes = new List<string>();
        var known = SavedScan.None;
        var toolset = new Lazy<string?>(Toolset); // a complete result does not need it
        string fingerprint;
        try
        {
            try
            {
                known = cache.GetSavedScan();
            }
            catch (JsonException ex)
            {
                Damaged(ex);
            }
            string? uncertain;
            using (StageClock.Measure("cache:fingerprint"))
                fingerprint = SolutionFingerprinter.Compute(options, normalizerVersion, known, toolset, out uncertain);
            if (uncertain is not null) notes.Add(Strings.Cache_Uncertain.With(uncertain));
        }
        catch (Exception ex)
        {
            notes.Add(Strings.Cache_NotUsed.With(ex.Message)); // fingerprinting failed → bypass cache
            return Explain(await inner.ExtractAsync(options, ct), notes);
        }

        if (notes.Count == 0)
            try
            {
                using (StageClock.Measure("cache:load"))
                    if (cache.TryLoad(fingerprint, normalizerVersion) is { } cached) return cached.LoadIssues is { Count: > 0 } ? Explain(cached, [Strings.Cache_FromIncomplete]) : cached;
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                Damaged(ex);
            }
        string? Toolset()
        {
            using var _ = StageClock.Measure("cache:toolset");
            try { return LoadState.Toolset(Path.GetDirectoryName(SolutionPath.Resolve(options.Path))!); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return null; } // it matters for an incomplete load only
        }
        void Damaged(Exception ex) => notes.Add(Strings.Cache_Damaged.With(ex.Message));

        _ = toolset.Value; // as the loader is about to see it
        if (inner is IIncrementalSource inc && options.Loader != LoaderKind.Buildalyzer)
        {
            try
            {
                return Explain(await ExtractIncrementalAsync(inc, options, Save, Damaged, ct), notes);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                // incremental unavailable (e.g. Buildalyzer fallback) → full extraction
                notes.Add(Strings.Cache_IncrementalFailed.With(ex.Message));
            }
        }

        var batch = await inner.ExtractAsync(options, ct);
        Save(batch);
        return Explain(batch, notes);

        void Save(UnitBatch result)
        {
            IReadOnlyList<LoadIssue> issues = result.LoadIssues ?? [];
            try
            {
                using var _ = StageClock.Measure("cache:load-state");
                var watched = LoadState.WatchedFiles(options, result, out string? unknown);
                if (unknown is not null) notes.Add(Strings.Cache_IncompleteNotSaved.With(unknown));
                // Something came or changed during the scan: nobody knows which part of the result has seen it.
                string? changed = issues.Count > 0 && (toolset.Value is null || Toolset() != toolset.Value) ? "SDK"
                    : LoadState.ChangedDuring(watched, started, ownRestore: result.LoaderUsed == "buildalyzer");
                if (changed is not null) notes.Add(Strings.Cache_ChangedNotSaved.With(changed));
                if (unknown is not null || changed is not null) return;
                result = result with { LoadInputs = watched };
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                notes.Add(Strings.Cache_NotSaved.With(ex.Message));
                return;
            }
            string key = Refine(options, fingerprint, known, toolset, result, started, notes);
            // A failure may be accidental, such as a locked file, and then nothing would tell that it is over.
            // So it counts only when the next scan of the same state meets exactly the same.
            bool confirmed = !issues.Any(i => i.Kind is LoadIssueKind.WorkspaceFailure or LoadIssueKind.ProjectSkipped) ||
                (known.Fingerprint == key && known.Issues.ToHashSet().SetEquals(issues));
            using (StageClock.Measure("cache:save"))
                cache.Save(key, result, normalizerVersion, confirmed);
        }
    }

    /// <summary>The key was computed before the load told all the sources, so the next scan would get another one and
    /// repeat the work. Anything edited during the scan keeps the old key: the result may describe either version.</summary>
    private string Refine(ScanOptions options, string fingerprint, SavedScan known, Lazy<string?> toolset, UnitBatch result, DateTime started,
        List<string> notes)
    {
        var found = new SavedScan(null, result.SourceFiles ?? [], result.ProjectFiles ?? [], result.LoadInputs ?? [], result.LoadIssues ?? []);
        var added = found.Sources.Except(known.Sources, StringComparer.Ordinal).Concat(found.Projects.Except(known.Projects, StringComparer.Ordinal))
            .Where(f => !SolutionFingerprinter.IsGenerated(f)).ToList();
        if (added.Count == 0 && found.Sources.Count == known.Sources.Count && found.Projects.Count == known.Projects.Count &&
            (found.Issues.Count > 0) == (known.Issues.Count > 0) && found.LoadInputs.SequenceEqual(known.LoadInputs, StringComparer.Ordinal)) return fingerprint;
        try
        {
            using var _ = StageClock.Measure("cache:fingerprint-again");
            string? changed = added.Find(f => File.GetLastWriteTimeUtc(f) >= started) ??
                (SolutionFingerprinter.Compute(options, normalizerVersion, known, toolset, out string? _) != fingerprint ? Strings.Cache_SourceOrProject : null);
            if (changed is not null)
            {
                notes.Add(Strings.Cache_NextOpens.With(changed));
                return fingerprint;
            }
            return SolutionFingerprinter.Compute(options, normalizerVersion, found, toolset, out string? _);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return fingerprint;
        }
    }

    /// <summary>A silent fallback looks like a slow scan. The reason is shown by --verbose and kept in JSON.</summary>
    private static UnitBatch Explain(UnitBatch batch, List<string> notes) =>
        notes.Count == 0 ? batch : batch with { LoadDiagnostics = [.. batch.LoadDiagnostics, .. notes] };

    private async Task<UnitBatch> ExtractIncrementalAsync(
        IIncrementalSource inc, ScanOptions opts, Action<UnitBatch> save, Action<Exception> damaged, CancellationToken ct)
    {
        var opened = await inc.GetMetadataAsync(opts, ct);
        var metadata = opened.Projects;
        Dictionary<string, ProjectCacheEntry> cachedProjects = new(StringComparer.OrdinalIgnoreCase);
        try
        {
            using (StageClock.Measure("cache:load-projects"))
                cachedProjects = cache.LoadProjects();
        }
        catch (Exception ex)
        {
            damaged(ex);
        }
        var publicApi = new System.Collections.Concurrent.ConcurrentDictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var ordered = TopoSort(metadata);
        var indexByName = ordered.Select((m, i) => (m.Name, Index: i))
            .ToDictionary(x => x.Name, x => x.Index, StringComparer.OrdinalIgnoreCase);
        var entries = new ProjectCacheEntry?[ordered.Count];
        var unitsByProject = new IReadOnlyList<ExtractedUnit>?[ordered.Count];
        var issuesByProject = new IReadOnlyList<LoadIssue>?[ordered.Count];

        // --tests exclude: name-based test projects nothing analyzed depends on are never compiled;
        // keep their prior cache entry (if any) so a later --tests include scan can reuse it.
        var skip = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (opts.Tests == TestsMode.Exclude)
        {
            var reachable = ProjectGraph.ReachableFromProduction(metadata.Select(m => (m.Name, m.IsTestByName, m.ProjectReferences)));
            skip.UnionWith(metadata.Where(m => m.IsTestByName && !reachable.Contains(m.Name)).Select(m => m.Name));
        }
        for (int i = 0; i < ordered.Count; i++)
        {
            var meta = ordered[i];
            if (!skip.Contains(meta.Name)) continue;
            if (cachedProjects.TryGetValue(meta.Name, out var ce))
            {
                entries[i] = ce;
                publicApi[meta.Name] = ce.PublicApiHash;
            }
        }

        // Topo levels: a project's semantic key needs its dependencies' public-API hashes, but projects
        // within one level are independent → compile/extract them in parallel.
        var depth = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        foreach (var meta in ordered)
            depth[meta.Name] = 1 + meta.ProjectReferences
                .Where(dep => depth.ContainsKey(dep)).Select(dep => depth[dep]).DefaultIfEmpty(0).Max();
        var levels = ordered.Where(m => !skip.Contains(m.Name))
            .GroupBy(m => depth[m.Name]).OrderBy(g => g.Key);

        // Extraction inputs must all invalidate the per-project entry: the fast-path fingerprint covers
        // them, but the incremental path would otherwise serve units extracted with old settings.
        string settings = $"|semantic={opts.Semantic}|tests={opts.Tests}|minTok={opts.MinTokens}|minStmt={opts.MinStatements}" +
            $"|norm={normalizerVersion}|exclude={string.Join(';', (opts.Excludes ?? []).Order(StringComparer.Ordinal))}";
        var projRefs = metadata.ToDictionary(m => m.Name, m => m.ProjectReferences, StringComparer.OrdinalIgnoreCase);
        var dependencies = ProjectGraph.Closures(projRefs);
        using (StageClock.Measure("incremental:extract-wall"))
            foreach (var level in levels)
            {
                await Parallel.ForEachAsync(level.ToList(),
                    new ParallelOptions { MaxDegreeOfParallelism = Environment.ProcessorCount, CancellationToken = ct },
                    async (meta, token) =>
                    {
                        int i = indexByName[meta.Name];
                        string semKey = SemanticKey.Compute(meta with { ProjectReferences = dependencies[meta.Name] }, publicApi) + settings;
                        ProjectCacheEntry entry;
                        if (cachedProjects.TryGetValue(meta.Name, out var ce) &&
                            ce.SemanticKey == semKey && FileHashesEqual(ce.FileHashes, meta.FileHashes))
                        {
                            publicApi[meta.Name] = ce.PublicApiHash;
                            entry = ce with { SemanticKey = semKey };
                        }
                        else
                        {
                            var pu = await inc.ExtractProjectAsync(meta.Name, opts, token);
                            publicApi[meta.Name] = pu.PublicApiHash;
                            entry = new ProjectCacheEntry(meta.Name, meta.Tfm, semKey, pu.PublicApiHash, meta.FileHashes, pu.IsTest, pu.Units, pu.FilesAnalyzed);
                            issuesByProject[i] = pu.LoadIssues;
                        }
                        entries[i] = entry;
                        unitsByProject[i] = entry.Units;
                    });
            }

        var units = new List<ExtractedUnit>();
        var issues = opened.LoadIssues.ToList();
        int projects = 0, files = 0;
        for (int i = 0; i < ordered.Count; i++)
        {
            if (unitsByProject[i] is not { } projectUnits || !opts.IncludesProject(ordered[i].Name, ordered[i].FilePath)) continue;
            if (opts.Tests == TestsMode.Exclude && entries[i]!.IsTest) continue; // reference-detected test project
            projects++;
            files += entries[i]!.FilesAnalyzed;
            units.AddRange(projectUnits);
            issues.AddRange(issuesByProject[i] ?? []);
        }

        var linkedSources = metadata.ToDictionary(m => m.Name, m => m.LinkedSourceDirs, StringComparer.OrdinalIgnoreCase);
        var batch = new UnitBatch(units, files, projects, "msbuild-incremental", false, [], opened.LoadDiagnostics,
            projRefs, linkedSources, issues, metadata.Select(m => m.FilePath).ToList(),
            metadata.SelectMany(m => m.FileHashes.Keys).Distinct(StringComparer.Ordinal).ToList(), opened.LoadInputs,
            opened.BuildOutputs);
        save(batch);
        using (StageClock.Measure("cache:save-projects"))
            cache.SaveProjects(entries.Where((e, i) => e is not null && issuesByProject[i] is not { Count: > 0 }).Select(e => e!));
        return batch;
    }

    private static bool FileHashesEqual(IReadOnlyDictionary<string, string> a, IReadOnlyDictionary<string, string> b)
    {
        if (a.Count != b.Count) return false;
        foreach (var kv in a)
            if (!b.TryGetValue(kv.Key, out var v) || v != kv.Value) return false;
        return true;
    }

    /// <summary>Dependencies first (Kahn); external references outside the solution are ignored.</summary>
    private static List<ProjectMetadata> TopoSort(IReadOnlyList<ProjectMetadata> projects)
    {
        var byName = projects.ToDictionary(p => p.Name, StringComparer.OrdinalIgnoreCase);
        var indegree = projects.ToDictionary(p => p.Name, _ => 0, StringComparer.OrdinalIgnoreCase);
        var dependents = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
        foreach (var p in projects)
            foreach (var dep in p.ProjectReferences)
                if (byName.ContainsKey(dep))
                {
                    indegree[p.Name]++;
                    (dependents.TryGetValue(dep, out var list) ? list : dependents[dep] = []).Add(p.Name);
                }

        var queue = new Queue<string>(projects.Where(p => indegree[p.Name] == 0).Select(p => p.Name));
        var ordered = new List<ProjectMetadata>();
        while (queue.Count > 0)
        {
            var name = queue.Dequeue();
            ordered.Add(byName[name]);
            if (dependents.TryGetValue(name, out var deps))
                foreach (var d in deps)
                    if (--indegree[d] == 0) queue.Enqueue(d);
        }
        // cycles (shouldn't happen) → append the rest so nothing is dropped
        if (ordered.Count < projects.Count)
            ordered.AddRange(projects.Where(p => !ordered.Contains(p)));
        return ordered;
    }

    public void Dispose() => (inner as IDisposable)?.Dispose();
}
