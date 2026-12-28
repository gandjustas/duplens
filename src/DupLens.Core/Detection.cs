namespace DupLens.Core;

/// <summary>Default detection profile (§5.4, §8). Configurable profiles arrive in M4.</summary>
public static class Detection
{
    public const int SubtreeMinSize = 8;        // q: Deckard-style bag granularity (nodes + tokens)
    public const int WinnowK = 5;               // k-gram size
    public const int WinnowW = 4;               // window → density ~2/(w+1)
    public const int MinHashPerms = 128;
    public const int LshBands = 32;             // b × r = 128, threshold ≈ (1/32)^(1/4) ≈ 0.42
    public const int LshRows = 4;

    public const double T3TokenGate = 0.7;
    public const double T3StructGate = 0.6;
    public const double SubsetContainmentGate = 0.8;
    public const double SubsetTokenGate = 0.5;
    public const double ShapeOnlyApiGate = 0.3;

    /// <summary>LSH buckets larger than this are skipped: such groups are dominated by identical units already
    /// covered by exact-hash families. Similar pairs in them are found by the exact fingerprint join.</summary>
    public const int MaxBucketSize = 128;

    /// <summary>LCS is O(n·m); beyond this budget Token falls back to winnowing Jaccard alone.</summary>
    public const long LcsCellBudget = 400_000;

    /// <summary>Gap tolerance (tokens) when merging adjacent matched winnow blocks into fragments.</summary>
    public const int FragmentGapTolerance = 5;

    /// <summary>Cap on matched winnow blocks considered per pair when merging fragments — bounds the
    /// work for pathologically repetitive units (e.g. generated-looking bodies).</summary>
    public const int MaxFragmentIntervals = 10_000;
}

/// <summary>Fusion weights + acceptance gates (§8). Default = the M1 values; M4 adds gate presets
/// (strict|default|lenient) and duplens.json overrides. Presets change gates only, not fusion weights.</summary>
public sealed record DetectionProfile(
    double StructWeight = 0.55,
    double TokenWeight = 0.30,
    double ApiWeight = 0.15,
    double T3TokenGate = Detection.T3TokenGate,
    double T3StructGate = Detection.T3StructGate,
    double SubsetContainmentGate = Detection.SubsetContainmentGate,
    double SubsetTokenGate = Detection.SubsetTokenGate,
    double ShapeOnlyApiGate = Detection.ShapeOnlyApiGate,
    double T4CosGate = 0.93,         // M3: hard cosine gate for SemanticT4
    double T4StructGate = 0.6,       // M3: T4 requires Struct≥0.6 OR ApiJaccard≥0.7
    double T4ApiGate = 0.7,
    double T4MinStruct = 0.2,        // P2: precision floor — reject near-zero-structure pairs (e.g. inverse ops)
    double CosCandidateGate = 0.85,  // M3: cosine threshold to propose a semantic candidate
    int FanInCap = 16)               // P0/A4: cap fan-in amplification so small popular clones don't outrank large ones
{
    public static DetectionProfile Default { get; } = new();

    /// <summary>Higher gates: fewer, higher-confidence findings (precision-first).</summary>
    public static DetectionProfile Strict { get; } = Default with
    {
        T3TokenGate = 0.8,
        T3StructGate = 0.7,
        SubsetContainmentGate = 0.9,
        SubsetTokenGate = 0.6,
        T4CosGate = 0.95,
        T4MinStruct = 0.3,
        CosCandidateGate = 0.88,
    };

    /// <summary>Lower gates: more candidates for manual review (recall-first).</summary>
    public static DetectionProfile Lenient { get; } = Default with
    {
        T3TokenGate = 0.6,
        T3StructGate = 0.5,
        SubsetContainmentGate = 0.7,
        SubsetTokenGate = 0.4,
        T4CosGate = 0.90,
        T4MinStruct = 0.15,
        CosCandidateGate = 0.80,
    };

    public static DetectionProfile? ByName(string? name) => name?.ToLowerInvariant() switch
    {
        null or "" or "default" => Default,
        "strict" => Strict,
        "lenient" => Lenient,
        _ => null,
    };
}
