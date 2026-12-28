using System.Data.Common;
using DupLens.Core;

namespace DupLens.Embeddings;

/// <summary>M3 T4 stage (§7), opt-in via --semantic. Embeds canonical text (cached by hash+model),
/// searches semantic candidates by cosine, applies the hard T4 gate, and adds SemanticT4 families
/// without duplicating existing pairs. Graceful: if Ollama is unavailable the
/// scan continues with T1–T3 unchanged (no crash).</summary>
public sealed class SemanticStage(IEmbedder embedder, VectorCache cache, ICandidateSearch? search = null,
    long? maxMemoryBytes = null) : ISemanticStage
{
    private readonly long _maxMemory = maxMemoryBytes ?? GC.GetGCMemoryInfo().TotalAvailableMemoryBytes / 2;
    private readonly ICandidateSearch _search = search ?? new BlockedSearch();

    public Task<IReadOnlyList<CloneFamily>> AugmentAsync(
        IReadOnlyList<ExtractedUnit> units, IReadOnlyList<CloneFamily> families, ScanOptions opts, CancellationToken ct) =>
        AugmentAsync(new UnitBatch(units, 0, 0, "", false, [], []), families, opts, ct);

    public async Task<IReadOnlyList<CloneFamily>> AugmentAsync(
        UnitBatch batch, IReadOnlyList<CloneFamily> families, ScanOptions opts, CancellationToken ct) =>
        (await AnalyzeAsync(batch, families, opts, ct)).Families;

    public async Task<SemanticResult> AnalyzeAsync(
        UnitBatch batch, IReadOnlyList<CloneFamily> families, ScanOptions opts, CancellationToken ct)
    {
        var groups = new Dictionary<UnitInfo, int>();
        for (int i = 0; i < families.Count; i++)
        {
            if (!Baseline.IsLogical(families[i])) continue;
            foreach (var member in families[i].Members)
                groups[member.Info] = i;
        }

        var scopes = batch.Units.Where(u => opts.Tests != TestsMode.Exclude || !u.Info.IsTest)
            .GroupBy(u => opts.Tests == TestsMode.Separate && u.Info.IsTest)
            .Select(scope => (Units: scope.ToList(),
                Name: opts.Tests == TestsMode.Include ? Strings.Scope_Both : scope.Key ? Strings.Scope_Tests : Strings.Scope_Main,
                Candidates: scope.Where(u => u.CanonicalText.Length > 0 &&
                        (opts.EmbedScope == EmbedScope.All || !groups.ContainsKey(u.Info)))
                    .OrderBy(u => u.Info.ProjectName, StringComparer.Ordinal)
                    .ThenBy(u => u.Info.SymbolKey, StringComparer.Ordinal).ToList())).ToList();
        IReadOnlyList<SemanticScope> Coverage(string? skipped) =>
            scopes.Select(s => new SemanticScope(s.Name, s.Units.Count, s.Candidates.Count, skipped)).ToList();

        using var limited = CancellationTokenSource.CreateLinkedTokenSource(ct);
        if (opts.SemanticBudget is { } budget) limited.CancelAfter(budget);
        if (embedder is OllamaEmbedder ollama)
        {
            string? reason;
            try { reason = await ollama.FindProblemAsync(limited.Token); }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                reason = Strings.T4_OllamaSlow.With(opts.SemanticBudget!.Value.TotalMinutes);
            }
            if (reason is not null)
            {
                return new(families, SemanticStatus.Skipped, Strings.T4_Skipped.With(reason), Scopes: Coverage(reason));
            }
        }

        var coverage = Coverage(Strings.T4_NotChecked).ToArray();
        string? warning = null;
        bool searched = false;
        var result = families.ToList();
        T4Diagnostics? diagnostics = null;
        var vectors = new Dictionary<Hash128, float[]>(); // shared by the scopes
        for (int s = 0; s < scopes.Count; s++)
        {
            var (units, _, candidates) = scopes[s];
            void Skip(string? reason) => coverage[s] = coverage[s] with { Skipped = reason };
            if (candidates.Count < 2)
            {
                Skip(Strings.T4_FewCandidates);
                continue;
            }
            var profile = opts.Profile ?? DetectionProfile.Default;
            List<ExtractedUnit>? needed = null;
            List<CloneFamily> found;
            T4Diagnostics diag;
            try
            {
                bool[] partnered;
                using (StageClock.Measure("t4:partners"))
                    partnered = PartnerFilter.Find(candidates, profile, limited.Token);
                if (BlockedSearch.RequiredBytes(partnered.Count(p => p), opts.Dims) > _maxMemory)
                {
                    warning = Strings.T4_NoMemory.With(partnered.Count(p => p));
                    Skip(Strings.T4_NoMemoryReason);
                    continue;
                }
                needed = candidates.Where((_, i) => partnered[i]).DistinctBy(u => u.CanonicalHash).ToList();
                using (StageClock.Measure("t4:vectors"))
                    await EmbedAllAsync(needed, vectors, limited.Token);
                (found, diag) = Search(candidates, partnered, vectors, groups, CallGraph.Build(units), batch, profile, limited.Token);
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested && limited.IsCancellationRequested)
            {
                // Vectors are saved batch by batch, so the next run continues where this one stopped.
                string reason = Strings.T4_BudgetSpent.With(opts.SemanticBudget!.Value.TotalMinutes);
                string progress = needed is null ? "" : Strings.T4_Progress.With(needed.Count(u => vectors.ContainsKey(u.CanonicalHash)), needed.Count);
                warning = Strings.T4_Partial.With(reason, progress);
                for (; s < scopes.Count; s++) Skip(reason);
                break;
            }
            catch (Exception ex) when (!ct.IsCancellationRequested &&
                ex is HttpRequestException or OperationCanceledException or InvalidDataException or DbException)
            {
                warning = Strings.T4_Failed.With(ex.Message);
                Skip(Strings.T4_FailedReason);
                break;
            }
            searched = true;
            Skip(null);
            result.AddRange(found);
            diagnostics = diagnostics is null ? diag : diagnostics.Merge(diag);
        }
        var status = warning is null ? SemanticStatus.Completed :
            searched ? SemanticStatus.Partial : SemanticStatus.Skipped;
        return new(result.OrderByDescending(f => f.Priority).ToList(), status, warning, diagnostics, coverage);
    }

    private (List<CloneFamily> Families, T4Diagnostics Diagnostics) Search(List<ExtractedUnit> candidates,
        bool[] partnered, Dictionary<Hash128, float[]> vectors, Dictionary<UnitInfo, int> groups, CallGraph graph, UnitBatch batch,
        DetectionProfile profile, CancellationToken ct)
    {
        var uf = new UnionFind(candidates.Count);
        // A T4 component may contain at most one representative of each stronger
        // family, including when two copies are connected transitively through a third.
        var represented = candidates.Select(u => groups.TryGetValue(u.Info, out int group)
            ? new HashSet<int> { group } : []).ToArray();
        var confirmed = new List<ConfirmedPair>();
        var divergent = new List<DivergentPair>();
        long considered, noPartner, noVector, belowCos;
        int apiDisjoint = 0,
            gateCos = 0, gateStructOrApi = 0, gateMinStruct = 0, behaviorDiv = 0, accepted = 0;
        var examples = new List<string>();

        // Verification is separate from component merging (review-f57d2a0): a passing pair is recorded even
        // when both ends already sit in one component — otherwise the graph loses the strongest edge of a triangle.
        void Verify(int i, int j, double cos, PairCheck check)
        {
            void Reject(string reason)
            {
                if (examples.Count >= MaxExamples) return; // the evidence is costly, and only examples need it here
                var shown = check.Evidence ?? PairVerifier.ComputeEvidence(candidates[i], candidates[j], profile);
                examples.Add($"{candidates[i].Info.Name} ↔ {candidates[j].Info.Name}: {reason} (cos {cos:F3}, struct {shown.Struct:F2}, api {shown.ApiJaccard:F2})");
            }

            // Similar control flow with completely disjoint API evidence is
            // insufficient to infer the same behavior (e.g. read vs write).
            if (check.ApiDisjoint)
            {
                apiDisjoint++;
                Reject("api disjoint");
                return;
            }
            if (cos < profile.T4CosGate && !check.SameWalk)
            {
                gateCos++;
                Reject("cos < T4CosGate");
                return;
            }
            var ev = check.Evidence!;
            if (ev.Struct < profile.T4StructGate && ev.ApiJaccard < profile.T4ApiGate && !check.SameWalk)
            {
                gateStructOrApi++;
                Reject("struct/api gate");
                return;
            }
            if (ev.Struct < profile.T4MinStruct && !check.SameWalk)
            {
                gateMinStruct++;
                Reject("struct < T4MinStruct");
                return;
            }
            var scored = ev with { Cos = cos, Score = SemanticMatcher.ScoreWithCos(ev, cos) };
            if (check.Difference is { } diff)
            {
                behaviorDiv++;
                divergent.Add(new DivergentPair(i, j, scored, diff));
                Reject("behavior divergent: " + diff);
                return;
            }
            accepted++;
            confirmed.Add(new ConfirmedPair(i, j, CloneKind.SemanticT4, scored));
            int ra = uf.Find(i), rb = uf.Find(j);
            if (ra == rb || represented[ra].Overlaps(represented[rb])) return;
            // T3 knows such a pair as well: the methods are in different families because a chain was split there.
            if (groups.ContainsKey(candidates[i].Info) && groups.ContainsKey(candidates[j].Info) && PairVerifier.PassesT3Gate(ev, profile)) return;
            uf.Union(i, j);
            int root = uf.Find(i);
            represented[root].UnionWith(represented[root == ra ? rb : ra]);
        }

        IReadOnlyList<CandidatePair> pairs;
        var walks = candidates.Select(u => u.WalkSig).ToArray();
        var rows = candidates.Select((u, i) => partnered[i] ? vectors.GetValueOrDefault(u.CanonicalHash) : null).ToArray();
        using (StageClock.Measure("t4:search"))
            pairs = AddSameWalks(_search.Find(rows, profile.CosCandidateGate, ct), rows, walks, profile.CosCandidateGate);

        using (StageClock.Measure("t4:verify"))
        {
            (considered, noPartner, noVector) = CountPairs(candidates, partnered, rows);
            belowCos = considered - noPartner - noVector;
            // Evidence does not depend on the order of pairs, decisions do: compute in parallel, decide in sequence.
            // Batches keep the evidence of rejected pairs from piling up on large solutions.
            var checks = new PairCheck[Math.Min(pairs.Count, 65536)];
            var parallel = new ParallelOptions { MaxDegreeOfParallelism = Math.Max(1, Environment.ProcessorCount / 2), CancellationToken = ct };
            for (int start = 0; start < pairs.Count; start += checks.Length)
            {
                int first = start, count = Math.Min(checks.Length, pairs.Count - start);
                Parallel.For(0, count, parallel, k => checks[k] = PairCheck.Of(
                    candidates[pairs[first + k].A], candidates[pairs[first + k].B], pairs[first + k].Cos, profile,
                    walks[pairs[first + k].A] is var walk && walk != default && walk == walks[pairs[first + k].B]));
                for (int k = 0; k < count; k++)
                {
                    if (checks[k].Overlaps) continue;
                    belowCos--;
                    Verify(pairs[start + k].A, pairs[start + k].B, pairs[start + k].Cos, checks[k]);
                }
            }
        }

        var assembler = new FamilyAssembler(candidates, graph, profile, batch.ProjectReferences, batch.LinkedSources);
        var edges = FamilyAssembler.ByComponent(uf, confirmed);
        var newFamilies = FamilyAssembler.Components(uf, candidates.Count).Where(c => c.Value.Count >= 2)
            .Select(c => assembler.Assemble(CloneKind.SemanticT4, c.Value, edges[c.Key].ToList(),
                location => Strings.T4_Hint.With(location)))
            .Concat(divergent.Select(assembler.AssembleDivergent)).ToList();

        var diagnostics = new T4Diagnostics(considered, noVector, belowCos, apiDisjoint,
            gateCos, gateStructOrApi, gateMinStruct, behaviorDiv, accepted, examples, noPartner);
        return (newFamilies, diagnostics);
    }

    private const int MaxExamples = 12;

    /// <summary>Adds methods with the same walk whose vectors are farther apart than the candidate gate.</summary>
    private static IReadOnlyList<CandidatePair> AddSameWalks(IReadOnlyList<CandidatePair> found,
        float[]?[] rows, Hash128[] walks, double minCos)
    {
        var added = new List<CandidatePair>();
        foreach (var same in Enumerable.Range(0, walks.Length).Where(i => walks[i] != default && rows[i] is not null)
            .GroupBy(i => walks[i]).Select(g => g.ToList()).Where(g => g.Count is > 1 and <= Detection.MaxBucketSize))
            for (int x = 0; x < same.Count; x++)
                for (int y = x + 1; y < same.Count; y++)
                    if (SemanticMatcher.Cosine(rows[same[x]]!, rows[same[y]]!) is var cos && cos < minCos)
                        added.Add(new CandidatePair(same[x], same[y], cos));
        return added.Count == 0 ? found : [.. found.Concat(added).OrderBy(p => p.A).ThenBy(p => p.B)];
    }

    /// <summary>What verification needs to know about a pair. Expensive parts stay empty when an earlier gate rejects it.</summary>
    /// <param name="SameWalk">Equal <see cref="ExtractedUnit.WalkSig"/>: the same computation as a loop or a LINQ chain, which
    /// cosine and structure underrate, so their gates do not apply.</param>
    private readonly record struct PairCheck(bool Overlaps, bool ApiDisjoint = false, CloneEvidence? Evidence = null, string? Difference = null, bool SameWalk = false)
    {
        public static PairCheck Of(ExtractedUnit a, ExtractedUnit b, double cos, DetectionProfile profile, bool sameWalk)
        {
            if (PairVerifier.OverlapsInSameFile(a, b)) return new(true);
            // Platform calls differ by the very form of the walk; only the solution's own members can contradict it.
            if (sameWalk && !PairVerifier.OwnApiDisjoint(a, b)) return new(false, false, PairVerifier.ComputeEvidence(a, b, profile), SameWalk: true);
            if (!a.ApiSet.IsDefaultOrEmpty && !b.ApiSet.IsDefaultOrEmpty && PairVerifier.ApiJaccard(a, b) == 0) return new(false, true);
            if (cos < profile.T4CosGate) return default;
            var evidence = PairVerifier.ComputeEvidence(a, b, profile);
            return SemanticMatcher.PassesT4Gate(cos, evidence, profile) &&
                BehaviorDiff.Classify(a.Behavior, b.Behavior, out string difference) == BehaviorCompat.Different
                ? new(false, false, evidence, difference) : new(false, false, evidence);
        }
    }

    /// <summary>All pairs of candidates, those of them where some method has no possible partner, and those without a vector
    /// although it was needed. A method and its local function in one file are never compared.</summary>
    private static (long Considered, long NoPartner, long NoVector) CountPairs(List<ExtractedUnit> candidates, bool[] partnered, float[]?[] rows)
    {
        long Pairs(Func<int, bool> take)
        {
            var taken = Enumerable.Range(0, candidates.Count).Where(take).ToList();
            long pairs = (long)taken.Count * (taken.Count - 1) / 2;
            foreach (var file in taken.GroupBy(i => candidates[i].Info.FilePath, StringComparer.OrdinalIgnoreCase))
            {
                var inFile = file.ToList();
                for (int x = 0; x < inFile.Count; x++)
                    for (int y = x + 1; y < inFile.Count; y++)
                        if (PairVerifier.OverlapsInSameFile(candidates[inFile[x]], candidates[inFile[y]])) pairs--;
            }
            return pairs;
        }
        long all = Pairs(_ => true), possible = Pairs(i => partnered[i]), compared = Pairs(i => rows[i] is not null);
        return (all, all - possible, possible - compared);
    }

    /// <summary>Adds the missing vectors: stored ones first, the rest from the model.</summary>
    private async Task EmbedAllAsync(List<ExtractedUnit> targets, Dictionary<Hash128, float[]> vectors, CancellationToken ct)
    {
        var unknown = targets.Where(u => !vectors.ContainsKey(u.CanonicalHash)).ToList();
        var stored = cache.Load(embedder.ModelId, unknown.Select(u => u.CanonicalHash.ToHex()), ct);
        if (unknown.Count == 0) return;
        // Vectors of different length are not comparable. Which length is right is known for sure only from the model.
        int length = cache.GetLength(embedder.ModelId) ?? 0;
        if (length == 0 && stored.Count > 0)
        {
            await ComputeAsync(unknown[..1], vectors, ct);
            length = vectors[unknown[0].CanonicalHash].Length;
            unknown.RemoveAt(0);
        }
        var missing = new List<ExtractedUnit>();
        foreach (var u in unknown)
        {
            if (stored.TryGetValue(u.CanonicalHash.ToHex(), out var vector) && vector.Length == length) vectors[u.CanonicalHash] = vector;
            else missing.Add(u);
        }
        await ComputeAsync(missing, vectors, ct);
        if (missing.Count == 0) return;

        length = vectors[missing[0].CanonicalHash].Length;
        await ComputeAsync(targets.Where(u => vectors[u.CanonicalHash].Length != length).ToList(), vectors, ct);
        if (targets.Exists(u => vectors[u.CanonicalHash].Length != length))
            throw new InvalidDataException(Strings.T4_Lengths);
    }

    private async Task ComputeAsync(List<ExtractedUnit> units, Dictionary<Hash128, float[]> vectors, CancellationToken ct)
    {
        foreach (var chunk in units.Chunk(32))
        {
            ct.ThrowIfCancellationRequested();
            var computed = await embedder.EmbedBatchAsync(chunk.Select(u => u.CanonicalText).ToList(), ct);
            if (computed.Count != chunk.Length || computed.Any(v => v.Length == 0 || !SemanticMatcher.IsComparable(v)))
                throw new InvalidDataException(Strings.T4_BadAnswer);
            // One transaction per batch: an interrupted run keeps the vectors it already paid for.
            cache.PutMany(embedder.ModelId, chunk.Zip(computed, (u, v) => (u.CanonicalHash.ToHex(), v)));
            for (int k = 0; k < chunk.Length; k++) vectors[chunk[k].CanonicalHash] = computed[k];
        }
    }
}
