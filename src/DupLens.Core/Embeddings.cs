namespace DupLens.Core;

/// <summary>Embedding backend abstraction (§7). The rest of the system knows only this; the Ollama
/// implementation lives in DupLens.Embeddings. Vectors are L2-normalized (cosine = dot product).</summary>
public interface IEmbedder
{
    /// <summary>Cache key identifying model + version + dims, e.g. ollama:qwen3-embedding:0.6b@d256:v1.</summary>
    string ModelId { get; }
    Task<float[]> EmbedAsync(string text, CancellationToken ct);
    Task<IReadOnlyList<float[]>> EmbedBatchAsync(IReadOnlyList<string> texts, CancellationToken ct);
}

public enum SemanticStatus { Disabled, Completed, Skipped, Partial }

/// <summary>Why T4 candidates were rejected (0.7.0 diagnostics) — answers "why is foreach→for
/// not found" with data instead of guesses. Counters are per considered pair, summed over scopes.</summary>
/// <param name="NoPartner">Pairs with a method that no other one matches in structure and API; its vector is not requested.</param>
public sealed record T4Diagnostics(
    long PairsConsidered = 0,
    long NoVector = 0,
    long BelowCosCandidate = 0,
    int ApiDisjoint = 0,
    int GateCos = 0,
    int GateStructOrApi = 0,
    int GateMinStruct = 0,
    int BehaviorDivergent = 0,
    int Accepted = 0,
    IReadOnlyList<string>? Examples = null,
    long NoPartner = 0)
{
    public T4Diagnostics Merge(T4Diagnostics o) => new(
        PairsConsidered + o.PairsConsidered, NoVector + o.NoVector,
        BelowCosCandidate + o.BelowCosCandidate, ApiDisjoint + o.ApiDisjoint,
        GateCos + o.GateCos, GateStructOrApi + o.GateStructOrApi, GateMinStruct + o.GateMinStruct,
        BehaviorDivergent + o.BehaviorDivergent, Accepted + o.Accepted,
        (Examples ?? []).Concat(o.Examples ?? []).Take(12).ToList(), NoPartner + o.NoPartner);
}

/// <summary>One search area of the T4 stage. Skipped is null when all its candidates were compared.</summary>
/// <param name="Methods">Methods in the area.</param>
/// <param name="Candidates">Methods selected for T4: all, or only those outside T1–T3 families.</param>
public sealed record SemanticScope(string Name, int Methods, int Candidates, string? Skipped = null);

public sealed record SemanticResult(IReadOnlyList<CloneFamily> Families,
    SemanticStatus Status = SemanticStatus.Completed, string? Warning = null,
    T4Diagnostics? Diagnostics = null, IReadOnlyList<SemanticScope>? Scopes = null);

/// <summary>Optional T4 stage (§7): embeds canonical text, searches semantic candidates, applies the T4
/// gate and adds SemanticT4 families. Injected into the Scanner only when --semantic is enabled.</summary>
public interface ISemanticStage
{
    async Task<SemanticResult> AnalyzeAsync(UnitBatch batch, IReadOnlyList<CloneFamily> families, ScanOptions opts, CancellationToken ct) =>
        new(await AugmentAsync(batch.Units, families, opts, ct));

    Task<IReadOnlyList<CloneFamily>> AugmentAsync(
        IReadOnlyList<ExtractedUnit> units, IReadOnlyList<CloneFamily> families, ScanOptions opts, CancellationToken ct);
}

/// <summary>T4 similarity math + acceptance gate (§7). Pure POCO, no backend dependency.</summary>
public static class SemanticMatcher
{
    /// <summary>Cosine similarity. Vectors are expected L2-normalized; falls back to full cosine otherwise.</summary>
    public static double Cosine(ReadOnlySpan<float> a, ReadOnlySpan<float> b)
    {
        if (a.Length != b.Length || a.Length == 0) return 0;
        double dot = 0, na = 0, nb = 0;
        for (int i = 0; i < a.Length; i++)
        {
            dot += (double)a[i] * b[i];
            na += (double)a[i] * a[i];
            nb += (double)b[i] * b[i];
        }
        double denom = Math.Sqrt(na) * Math.Sqrt(nb);
        return denom == 0 ? 0 : dot / denom;
    }

    /// <summary>Hard T4 gate (§7): cos ≥ 0.93 AND (Struct ≥ 0.6 OR ApiJaccard ≥ 0.7), plus a small
    /// Struct floor to reject near-zero-structure pairs (e.g. inverse operations like ToBytes/FromBytes).
    /// Embedding-only candidates are never accepted on cosine alone.</summary>
    public static bool PassesT4Gate(double cos, CloneEvidence e, DetectionProfile? profile = null)
    {
        var p = profile ?? DetectionProfile.Default;
        return cos >= p.T4CosGate
            && (e.Struct >= p.T4StructGate || e.ApiJaccard >= p.T4ApiGate)
            && e.Struct >= p.T4MinStruct;
    }

    /// <summary>Fusion score with embeddings (§8): 0.40·Struct + 0.25·Token + 0.20·Cos + 0.15·Api.</summary>
    public static double ScoreWithCos(CloneEvidence e, double cos) =>
        0.40 * e.Struct + 0.25 * e.Token + 0.20 * cos + 0.15 * e.ApiJaccard;

    /// <summary>A vector without a direction, or with a value that is not a number, is similar to nothing.</summary>
    public static bool IsComparable(float[] v) => Array.TrueForAll(v, float.IsFinite) && Array.Exists(v, x => x != 0);

    /// <summary>L2-normalize a vector in place (Matryoshka truncation renormalization, §7).</summary>
    public static float[] Normalize(float[] v)
    {
        double norm = 0;
        foreach (var x in v) norm += (double)x * x;
        norm = Math.Sqrt(norm);
        if (norm == 0) return v;
        var r = new float[v.Length];
        for (int i = 0; i < v.Length; i++) r[i] = (float)(v[i] / norm);
        return r;
    }
}
