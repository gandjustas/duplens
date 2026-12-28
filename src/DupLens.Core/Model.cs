using System.Buffers.Binary;
using System.Collections.Immutable;
using System.Text.Json.Serialization;

namespace DupLens.Core;

public enum UnitKind { Method, Constructor, Accessor, LocalFunction, Operator, Conversion }

/// <summary>Lower value = stronger evidence. SemanticT4 (M3, opt-in) is weaker than syntactic T3;
/// ShapeOnly/GuardLike/BehaviorDivergent are informational, lowered-priority categories.</summary>
public enum CloneKind { ExactT1, RenamedT2, ParametricT2P, GappedT3, SemanticT4, ShapeOnly, BehaviorDivergent, GuardLike, SharedFile, FrameworkTemplate }

/// <summary>128-bit fingerprint (XxHash128).</summary>
public readonly record struct Hash128(ulong Hi, ulong Lo)
{
    public string ToHex() => $"{Hi:x16}{Lo:x16}";

    public static Hash128 FromBytes(ReadOnlySpan<byte> b) =>
        new(BinaryPrimitives.ReadUInt64LittleEndian(b[..8]),
            BinaryPrimitives.ReadUInt64LittleEndian(b[8..16]));

    public static Hash128 ParseHex(string hex) =>
        new(Convert.ToUInt64(hex[..16], 16), Convert.ToUInt64(hex[16..32], 16));

    public void WriteTo(System.IO.Hashing.XxHash128 hasher)
    {
        Span<byte> buf = stackalloc byte[16];
        BinaryPrimitives.WriteUInt64LittleEndian(buf[..8], Hi);
        BinaryPrimitives.WriteUInt64LittleEndian(buf[8..], Lo);
        hasher.Append(buf);
    }
}

/// <summary>Where a unit lives (POCO, no Roslyn types — survives caching).</summary>
public sealed record UnitInfo(
    string FilePath,
    string ProjectName,
    string Tfm,
    string SymbolKey,
    UnitKind Kind,
    string OwnerType,
    string Name,
    int StartOffset,
    int EndOffset,
    int StartLine,
    int EndLine,
    int TokenCount,
    int StatementCount,
    bool IsTest);

/// <summary>One normalized token. Kind is the raw syntax kind (a number, no Roslyn dependency);
/// Line is the 0-based line offset within the unit (approximate for blockified expression bodies).</summary>
public readonly record struct NormToken(ushort Kind, string Text, int Line);

/// <summary>Winnowing fingerprint: k-gram hash + its token position.</summary>
public readonly record struct WinnowFingerprint(ulong Hash, int Pos);

/// <summary>Graph edge kinds (§6).</summary>
public enum EdgeKind { Calls, UsesType, Inherits, Implements, Overrides, Contains }

/// <summary>An outgoing reference from a unit to a resolved symbol (declaration id).</summary>
public readonly record struct SymbolRef(string CalleeDocId, EdgeKind Kind);

/// <summary>A unit plus its fingerprints. M0 fields are syntactic; M1 adds the semantic content
/// signature and the verification features (tokens, subtree bag, winnowing, resolved API set).</summary>
public sealed record ExtractedUnit(
    UnitInfo Info,
    Hash128 RawTokenHash,   // T1: original token stream, trivia ignored
    Hash128 ShapeHash,      // T2: alpha-renamed shape, literals kept
    Hash128 ShapeHashP,     // T2p: shape with literal placeholders
    Hash128 ContentSig = default,                    // M1: resolved symbols/types sequence
    ImmutableArray<NormToken> Tokens = default,      // M1: normalized stream (parametric literals)
    ImmutableArray<Hash128> SubtreeBag = default,    // M1: subtree hashes (size ≥ q), sorted, with repeats
    ImmutableArray<WinnowFingerprint> Fps = default, // M1: winnowing (hash, pos)
    ImmutableArray<string> ApiSet = default,         // M1: distinct resolved callees + used types
    ImmutableArray<SymbolRef> Refs = default,        // M2: outgoing graph edges (calls/uses-type/…)
    string CanonicalText = "",                       // M3: canonical rendering for embeddings (opt-in)
    Hash128 CanonicalHash = default,                 // M3: hash of CanonicalText (vector cache key)
    bool IsFrameworkTemplate = false,                // P1/A5: override of a well-known framework member (Initialize/Dispose/Equals…)
    ImmutableArray<string> Behavior = default,       // 0.7.0: ordered statement behavior summaries (IOperation)
    Hash128 BehaviorSig = default,                   // 0.7.0: hash of the Behavior sequence
    Hash128 WalkSig = default,                       // 0.9.0: the computation over a collection, equal for loops and LINQ chains
    Hash128 OwnerHash = default,                     // tokens of the whole containing type; default for a partial one
    int OwnerTokens = 0);                            // their number

public enum LoadIssueKind { LoaderFallback, WorkspaceFailure, ProjectSkipped, UnresolvedReferences }

/// <summary>Evidence that part of the solution was not loaded or bound, so findings may be incomplete.
/// Any issue makes --strict-load return 2.</summary>
/// <param name="Detail">What the cache keeps: a message of another program, or its part in the text of <paramref name="Code"/>.
/// The text itself is composed when it is shown, because the next run may speak another language.</param>
public sealed record LoadIssue(LoadIssueKind Kind, string Detail, string? Project = null,
    LoadIssueCode Code = LoadIssueCode.Foreign, int Count = 0)
{
    [JsonIgnore]
    public string Message => Code switch
    {
        LoadIssueCode.Fallback => Strings.Load_Fallback.With(Detail),
        LoadIssueCode.NoCompilation => Strings.Load_NoCompilation,
        LoadIssueCode.BuildalyzerFailed => Strings.Load_BuildalyzerFailed.With(Detail),
        LoadIssueCode.BuildalyzerNoOptions => Strings.Load_BuildalyzerNoOptions,
        LoadIssueCode.Unresolved => Strings.Load_Unresolved.With(Detail, Count),
        _ => Detail,
    };
}

/// <summary>Which text a load issue has. Foreign: it came from MSBuild as it is.</summary>
public enum LoadIssueCode { Foreign, Fallback, NoCompilation, BuildalyzerFailed, BuildalyzerNoOptions, Unresolved }

/// <summary>Everything one extraction pass produced.</summary>
public sealed record UnitBatch(
    IReadOnlyList<ExtractedUnit> Units,
    int FilesAnalyzed,
    int ProjectsAnalyzed,
    string LoaderUsed,
    bool FromCache,
    IReadOnlyList<string> Warnings,
    IReadOnlyList<string> LoadDiagnostics,
    IReadOnlyDictionary<string, IReadOnlyList<string>>? ProjectReferences = null, // M2: project dep graph (LCA)
    IReadOnlyDictionary<string, IReadOnlyList<string>>? LinkedSources = null,    // P2/A8: project → shared linked-source dirs
    IReadOnlyList<LoadIssue>? LoadIssues = null,
    IReadOnlyList<string>? ProjectFiles = null,                                  // loaded projects: the cache watches their folders
    IReadOnlyList<string>? SourceFiles = null,                                   // all their sources, with units or without
    IReadOnlyList<string>? LoadInputs = null,                                    // other files the load read or missed: they may repair an incomplete one
    IReadOnlyList<string>? BuildOutputs = null);                                 // assemblies of the loaded projects, which are read from sources instead; not kept in the cache

/// <summary>Verification evidence for a pair (§5.4). Cos is populated only for T4 (M3, opt-in).</summary>
public sealed record CloneEvidence(
    double Struct,       // multiset Jaccard over subtree bags
    double Token,        // blend of winnowing Jaccard and LCS ratio
    double Containment,  // |A∩B| / min(|A|,|B|) over fingerprint sets
    double ApiJaccard,   // Jaccard over resolved callee/type sets
    double Score,        // fusion (weights from DetectionProfile)
    double Cos = 0);     // M3: embedding cosine similarity (0 when embeddings disabled)

/// <summary>A matched fragment between two units (absolute line ranges, approximate).</summary>
public readonly record struct FragmentPair(
    int StartLineA, int EndLineA, int StartLineB, int EndLineB, int TokensMatched);

/// <summary>A pairwise-identical (shape+content+calls) subset of a family, large enough to extract.
/// Members use the "Project · SymbolKey" format (same as CloneFamily.AddedMembers).
/// Blocks = the subgroup contains at least one exact pair absent from the baseline subgroups.</summary>
public sealed record ExactSubgroup(IReadOnlyList<string> Members, bool Blocks = false);

/// <summary>The pair the family Evidence/Fragments were computed for ("Project · SymbolKey" each).</summary>
public sealed record MemberPair(string A, string B);

/// <summary>A confirmed pair inside a family: exact-class edges carry the kind only (hashes prove
/// identity, Evidence null); T3/T4 edges carry verified evidence and matched fragments.</summary>
public sealed record CloneEdge(string A, string B, CloneKind Kind,
    CloneEvidence? Evidence = null, IReadOnlyList<FragmentPair>? Fragments = null);

public sealed record CloneFamily(
    CloneKind Kind,
    IReadOnlyList<ExtractedUnit> Members,
    double Priority,
    string Hint,
    bool IsTest,
    CloneEvidence? Evidence = null,
    IReadOnlyList<FragmentPair>? Fragments = null,
    Hash128 FamilyFingerprint = default,   // stable across line shifts (baseline/SARIF key)
    int FanIn = 0,                         // max caller count among members (graph, M2)
    string? RefactorLocation = null,       // LCA-based refactor target (graph, M2)
    bool IsNew = false,
    ReviewLevel Review = ReviewLevel.Inspect,
    FamilyChange Change = FamilyChange.Uncompared,
    IReadOnlyList<string>? AddedMembers = null,
    IReadOnlyList<ExactSubgroup>? ExactSubgroups = null,
    MemberPair? EvidencePair = null,
    IReadOnlyList<CloneEdge>? Edges = null,        // confirmed pair graph (P0, review-38a44d6)
    IReadOnlyList<string>? Satellites = null,      // weakly attached members outside the core
    int UnverifiedPairs = 0,                       // large families: pairs neither confirmed nor rejected
    RefactorScope? Scope = null,                   // 0.9.0: boundary a shared implementation has to cross
    RefactoringCost? Cost = null,                  // 0.9.0: price of uniting the copies, apart from similarity
    RefactoringAdvice? Advice = null,              // 0.9.0: what to do, why, and what to keep
    string? Topic = null)                          // 0.9.0: findings about the same copied types; id = the first one's fingerprint
{
    // Pair-novelty only: a subgroup blocks when it contains an exact pair absent from the baseline.
    // A family-level Extract clause would re-block known cores whenever a weak satellite is added;
    // every Extract verdict implies an exact subgroup, so the subgroup path covers all cases.
    public bool BlocksNewCode => ExactSubgroups?.Any(s => s.Blocks) ?? false;
    public bool IsMixed => Members.Any(m => m.Info.IsTest) && Members.Any(m => !m.Info.IsTest);

    /// <summary>Core members drive the verdict/priority; satellites stay listed but do not dilute it.</summary>
    public IReadOnlyList<ExtractedUnit> CoreMembers =>
        Satellites is not { Count: > 0 } sat ? Members :
        Members.Where(m => !sat.Contains(MemberId.Of(m), StringComparer.Ordinal)).ToList();

    /// <summary>Sets of copies inside a family of similar methods, the largest first: that one is the core.
    /// Empty when the whole family is one set.</summary>
    public IReadOnlyList<CopySet> CopySets()
    {
        var sets = FamilyCore.CopySets(Members, m => m).Select(s => new CopySet(s, !AreSame(s))).ToList();
        return sets is [var only] && only.Members.Count == Members.Count ? [] : sets;
    }

    /// <summary>The category names the strongest pair. True when other members are only similar to it.</summary>
    public bool HasWeakerMembers => Kind is CloneKind.ExactT1 or CloneKind.RenamedT2 && !AreSame(Members);

    /// <summary>The core members differ at most in names.</summary>
    internal bool CoreIsSame => AreSame(CoreMembers);

    private static bool AreSame(IReadOnlyList<ExtractedUnit> units) =>
        units.All(u => u.ShapeHash == units[0].ShapeHash && u.ContentSig == units[0].ContentSig);
}

/// <param name="LiteralsDiffer">The bodies differ in literal values, otherwise only in names.</param>
public sealed record CopySet(IReadOnlyList<ExtractedUnit> Members, bool LiteralsDiffer);

public sealed record ScanResult(
    IReadOnlyList<CloneFamily> Families,
    int UnitsAnalyzed,
    int FilesAnalyzed,
    int ProjectsAnalyzed,
    TimeSpan Elapsed,
    bool FromCache,
    string LoaderUsed,
    IReadOnlyList<string> Warnings,
    IReadOnlyList<string> LoadDiagnostics,
    IReadOnlyList<string>? Projects = null,          // P1/A7: loaded project names
    string? GitRevision = null,                      // P1/A7: short git sha of the scanned tree
    bool GitDirty = false,
    SemanticStatus SemanticStatus = SemanticStatus.Disabled,
    string? SemanticWarning = null,
    T4Diagnostics? T4Diag = null,                    // 0.7.0: T4 rejection-reason counters
    IReadOnlyList<LoadIssue>? LoadIssues = null,     // 0.8.0: incomplete load, see --strict-load
    FailOnPolicy FailOn = FailOnPolicy.Any,          // 0.8.0: exit-code policy of this scan
    IReadOnlyList<SemanticScope>? SemanticScopes = null, // 0.9.0: T4 coverage by search area
    InformationalDetail Informational = InformationalDetail.Summary, // 0.9.0: how reports show informational findings
    SharedFragments? Fragments = null,               // parts of otherwise different methods that repeat
    IReadOnlyList<ExtendedCopy>? ExtendedCopies = null, // a method with something added to a copy of another one
    bool IsGate = false)                             // "duplens ci": copies in tests do not fail the build
{
    /// <summary>Whether a family fails the scan under the selected policy.</summary>
    public bool Fails(CloneFamily f) => !(IsGate && f.IsTest) && FailOn switch
    {
        FailOnPolicy.None => false,
        FailOnPolicy.Actionable => f.BlocksNewCode,
        FailOnPolicy.New => f.IsNew && Baseline.IsLogical(f),
        _ => Baseline.IsLogical(f),
    };

    /// <summary>Baseline verdict shown in reports: what the "new" policy fails on, otherwise a new exact pair.</summary>
    public bool BlocksAgainstBaseline(CloneFamily f) =>
        IsGate || FailOn == FailOnPolicy.New ? Fails(f) : f.BlocksNewCode;
}

public sealed record ScanOptions(
    string Path,
    LoaderKind Loader = LoaderKind.Auto,
    int MinTokens = 30,
    int MinStatements = 5,
    TestsMode Tests = TestsMode.Separate,
    IReadOnlyList<string>? Excludes = null,
    IReadOnlyList<string>? Projects = null,
    bool Semantic = false,           // M3: enable T4 embeddings (opt-in, off by default)
    string OllamaUrl = "http://localhost:11434",
    string Model = "qwen3-embedding:0.6b",
    int Dims = 256,                  // Matryoshka truncate + L2 renormalize
    EmbedScope EmbedScope = EmbedScope.Unclustered,
    DetectionProfile? Profile = null, // M4: gate preset + duplens.json overrides (null = Default)
    TimeSpan? SemanticBudget = null,  // time for vectors and search of T4; null = unlimited
    IReadOnlyList<string>? SolutionProjects = null, // full paths from a .slnf; null = the whole solution
    ExtractSize? CopySize = null)     // copies worth a common method; null = Default
{
    public const int MaxSemanticMinutes = 7 * 24 * 60;

    /// <summary>--project globs match the project name or path; no globs select everything.</summary>
    public bool IncludesProject(string name, string filePath) =>
        (SolutionProjects is null || SolutionProjects.Contains(filePath, StringComparer.OrdinalIgnoreCase)) &&
        (Projects is not { Count: > 0 } || Glob.IsMatchAny(name, Projects) || Glob.IsMatchAny(filePath, Projects));
}

/// <summary>The least size of exact copies that are worth a common method and fail the "actionable" gate.</summary>
public sealed record ExtractSize(int MinTokens = 50, int MinStatements = 3)
{
    public static readonly ExtractSize Default = new();

    public bool Fits(int tokens, int statements, bool template) => tokens >= MinTokens && statements >= MinStatements && !template;

    public bool Fits(ExtractedUnit m) => Fits(m.Info.TokenCount, m.Info.StatementCount, m.IsFrameworkTemplate);
}

/// <summary>Produces units for a solution. Implemented by Roslyn source and cache decorator.</summary>
public interface IUnitSource
{
    Task<UnitBatch> ExtractAsync(ScanOptions options, CancellationToken ct);
}

public interface IReportWriter
{
    string Format { get; }
    Task WriteAsync(ScanResult result, string? outDir, CancellationToken ct);
}
