using System.IO.Hashing;
using System.Text;

namespace DupLens.Core;

/// <summary>
/// Disjoint families, strongest evidence wins.
///  1. Exact edges: (ShapeHashP, ContentSig) groups → T1/T2/T2p (content-aware).
///  2. T3 candidates: MinHash-LSH + exact join of winnowing fingerprints → verification gates; then graph
///     expansion (callers(A)×callers(B), §6) — clones run in packs.
///  3. Families = connected components, chains split where most pairs are not clones; category = strongest edge; small guard families → guard-like.
///  4. Leftover singletons with matching shape but different semantics → shape-only.
/// Ranking (§8): maxScore × log₂(1+tokens) × log₂(1+fanIn) × crossProjectBoost (churn arrives M4).
/// </summary>
public static class DuplicateGrouper
{
    /// <summary>Families above this size keep unverified pairs instead of checking every pair.</summary>
    private const int FullVerificationLimit = 16;

    /// <param name="warnings">Receives a message for every search budget that was hit.</param>
    public static IReadOnlyList<CloneFamily> Group(
        IReadOnlyList<ExtractedUnit> units, TestsMode tests, DetectionProfile? profile = null,
        IReadOnlyDictionary<string, IReadOnlyList<string>>? projectReferences = null,
        IReadOnlyDictionary<string, IReadOnlyList<string>>? linkedSources = null,
        GroupingLimits? limits = null, ICollection<string>? warnings = null)
    {
        List<CloneFamily> Scope(IReadOnlyList<ExtractedUnit> scope) =>
            GroupCore(scope, profile ?? DetectionProfile.Default, projectReferences, linkedSources, limits ?? GroupingLimits.Default, warnings);

        var families = new List<CloneFamily>();
        if (tests == TestsMode.Include)
            families.AddRange(Scope(units));
        else
            families.AddRange(Scope(units.Where(u => !u.Info.IsTest).ToList()));
        if (tests == TestsMode.Separate)
            families.AddRange(Scope(units.Where(u => u.Info.IsTest).ToList()));
        return families.Select(ReclassifySharedFile).Select(ReclassifyFrameworkTemplate)
            .OrderByDescending(f => f.Priority).ThenByDescending(f => f.Members.Count).ToList();
    }

    /// <summary>A family of identical overrides of a well-known framework member (Initialize/Dispose/
    /// Equals…) is an expected "flat" template, not refactoring debt — reclassify as informational.</summary>
    private static CloneFamily ReclassifyFrameworkTemplate(CloneFamily f)
    {
        if (f.Members.Count < 2 || !f.Members.All(m => m.IsFrameworkTemplate)) return f;
        return f with
        {
            Kind = CloneKind.FrameworkTemplate,
            Priority = Math.Round(f.Priority * 0.1, 1),
            Hint = Strings.Hint_FrameworkTemplate,
        };
    }

    /// <summary>A family whose members are the SAME physical method (file + span) compiled into several
    /// projects is a shared/linked file (Compile Include … Link), not duplication — standard for
    /// analyzers/tools that cannot reference each other's assemblies. Reclassify as informational.</summary>
    private static CloneFamily ReclassifySharedFile(CloneFamily f)
    {
        if (f.Members.Count < 2) return f;
        var first = f.Members[0].Info;
        bool sameSpan = f.Members.All(m =>
            string.Equals(m.Info.FilePath, first.FilePath, StringComparison.OrdinalIgnoreCase)
            && m.Info.StartOffset == first.StartOffset && m.Info.EndOffset == first.EndOffset);
        bool multiProject = f.Members.Select(m => m.Info.ProjectName).Distinct(StringComparer.OrdinalIgnoreCase).Count() > 1;
        if (!sameSpan || !multiProject) return f;
        return f with
        {
            Kind = CloneKind.SharedFile,
            Priority = Math.Round(f.Priority * 0.1, 1),
            Hint = Strings.Hint_SharedFile,
        };
    }

    private static List<CloneFamily> GroupCore(
        IReadOnlyList<ExtractedUnit> units, DetectionProfile profile,
        IReadOnlyDictionary<string, IReadOnlyList<string>>? projectReferences,
        IReadOnlyDictionary<string, IReadOnlyList<string>>? linkedSources,
        GroupingLimits limits, ICollection<string>? warnings)
    {
        if (units.Count < 2) return [];
        // Build the graph from THIS scope's units so caller indices match the local indexing.
        var graph = CallGraph.Build(units);
        var uf = new UnionFind(units.Count);
        var ledger = new PairLedger(units, profile);

        var exactKinds = UnionExactClasses(units, uf, ledger);
        UnionGappedPairs(uf, ledger, graph, profile, new T3CandidateGenerator(units, limits, warnings));
        var components = FamilyAssembler.Components(uf, units.Count);
        CompleteSmallFamilies(components.Values, ledger);
        uf = SplitChains(components.Values, units, ledger);
        components = FamilyAssembler.Components(uf, units.Count);
        CompleteSmallFamilies(components.Values, ledger);

        var kinds = KindsByComponent(uf, exactKinds);
        var edges = FamilyAssembler.ByComponent(uf, ledger.Confirmed);
        var rejected = ledger.Rejected.Where(k => uf.Find(k.A) == uf.Find(k.B)).ToLookup(k => uf.Find(k.A));
        var assembler = new FamilyAssembler(units, graph, profile, projectReferences, linkedSources);

        var families = new List<CloneFamily>();
        foreach (var (root, members) in components)
        {
            if (members.Count < 2) continue;
            var kind = kinds.GetValueOrDefault(root, CloneKind.GappedT3);
            var local = edges[root].ToList();
            int possiblePairs = members.Count * (members.Count - 1) / 2;
            families.Add(Downgrade(assembler.Assemble(kind, members, local, location => Strings.Hint_Default.With(location)) with
            {
                UnverifiedPairs = Math.Max(0, possiblePairs - local.Count - rejected[root].Count()),
            }));
        }
        families.AddRange(ledger.Divergent.Select(assembler.AssembleDivergent));
        families.AddRange(ShapeOnlyFamilies(units, components.Values.Where(c => c.Count == 1).Select(c => c[0]), profile));
        return families;
    }

    /// <summary>Exact families are content-aware. The kind is per PAIR (a parametric class can contain
    /// renamed-exact pairs: review-48a3ede), the class kind is its strongest pair, independent of member
    /// order (review-f57d2a0). Returns (any member, class kind) for every class.</summary>
    private static List<(int Member, CloneKind Kind)> UnionExactClasses(IReadOnlyList<ExtractedUnit> units, UnionFind uf, PairLedger ledger)
    {
        var kinds = new List<(int, CloneKind)>();
        foreach (var g in Enumerable.Range(0, units.Count).GroupBy(i => (units[i].ShapeHashP, units[i].ContentSig)))
        {
            var members = g.ToList();
            if (members.Count < 2) continue;
            var strongest = CloneKind.ParametricT2P;
            for (int a = 0; a < members.Count; a++)
                for (int b = a + 1; b < members.Count; b++)
                {
                    var ua = units[members[a]];
                    var ub = units[members[b]];
                    var kind = ua.RawTokenHash == ub.RawTokenHash ? CloneKind.ExactT1
                             : ua.ShapeHash == ub.ShapeHash ? CloneKind.RenamedT2
                             : CloneKind.ParametricT2P;
                    if (kind < strongest) strongest = kind;
                    ledger.AddExact(members[a], members[b], kind);
                }
            for (int j = 1; j < members.Count; j++) uf.Union(members[0], members[j]);
            kinds.Add((members[0], strongest));
        }
        return kinds;
    }

    private static void UnionGappedPairs(UnionFind uf, PairLedger ledger, CallGraph graph, DetectionProfile profile, T3CandidateGenerator candidates)
    {
        var accepted = new List<(int A, int B)>();
        void TryUnion(IEnumerable<(int A, int B)> pairs)
        {
            foreach (var (a, b) in pairs)
            {
                if (uf.Find(a) == uf.Find(b) || !ledger.VerifyT3(a, b)) continue;
                uf.Union(a, b);
                accepted.Add(a < b ? (a, b) : (b, a));
            }
        }
        TryUnion(candidates.BySubtrees());
        TryUnion(candidates.ByFingerprints(profile));
        TryUnion(candidates.ByCallers(graph, accepted.ToList()));
    }

    /// <summary>Candidate generation never proposes pairs whose ends were already unioned, so verify every
    /// remaining pair of a small family directly (review-48a3ede). Large families keep unverified pairs
    /// distinct from rejected ones (UnverifiedPairs).</summary>
    private static void CompleteSmallFamilies(IEnumerable<List<int>> components, PairLedger ledger)
    {
        foreach (var members in components)
        {
            if (members.Count is < 2 or > FullVerificationLimit) continue;
            for (int a = 0; a < members.Count; a++)
                for (int b = a + 1; b < members.Count; b++)
                    ledger.VerifyT3(members[a], members[b]);
        }
    }

    private static UnionFind SplitChains(IEnumerable<List<int>> components, IReadOnlyList<ExtractedUnit> units, PairLedger ledger)
    {
        var parts = new UnionFind(units.Count);
        var similarity = ledger.Similarity();
        foreach (var part in components.SelectMany(c => FamilySplitter.Split(c, units, similarity)))
            for (int i = 1; i < part.Count; i++) parts.Union(part[0], part[i]);
        return parts;
    }

    /// <summary>Strongest exact class per component; components without one are held together by T3 only.</summary>
    private static Dictionary<int, CloneKind> KindsByComponent(UnionFind uf, List<(int Member, CloneKind Kind)> exact) =>
        exact.GroupBy(e => uf.Find(e.Member)).ToDictionary(g => g.Key, g => g.Min(e => e.Kind));

    /// <summary>Lowers families that are legitimate similarity rather than refactoring targets.</summary>
    private static CloneFamily Downgrade(CloneFamily f)
    {
        if (f.Members.All(IsGuardLike))
            return f with
            {
                Kind = CloneKind.GuardLike,
                Priority = Math.Round(f.Priority * 0.3, 1),
                Hint = Strings.Hint_GuardLike,
            };
        // A6: test T3 with near-full containment but low structure is usually a shared arrange +
        // different asserts — deprioritize as likely noise rather than a refactoring target.
        if (f is { IsTest: true, Kind: CloneKind.GappedT3, Evidence: { Containment: >= 0.85, Struct: <= 0.5 } })
            return f with
            {
                Priority = Math.Round(f.Priority * 0.2, 1),
            };
        return f;
    }

    /// <summary>Shape-only matches among leftover singletons (DTO/mapper/CRUD noise — informational).</summary>
    private static IEnumerable<CloneFamily> ShapeOnlyFamilies(
        IReadOnlyList<ExtractedUnit> units, IEnumerable<int> singletons, DetectionProfile profile)
    {
        foreach (var g in singletons.GroupBy(i => units[i].ShapeHashP))
        {
            var first = units[g.First()];
            var members = g.Select(i => units[i]).Where(u => ReferenceEquals(u, first) ||
                (u.ContentSig != first.ContentSig && PairVerifier.ApiJaccard(u, first) < profile.ShapeOnlyApiGate)).ToList();
            if (members.Count < 2) continue;
            yield return new CloneFamily(
                CloneKind.ShapeOnly, members, ComputePriority(members, 0, 1.0, profile),
                Strings.Hint_ShapeOnly,
                members.All(m => m.Info.IsTest), FamilyFingerprint: FamilyFingerprint(members));
        }
    }

    /// <summary>T3 and T4 independently report the same behavior-divergent pair (review-aa50321).
    /// Merge informational duplicates by their members (the fingerprint has no project names, so it is
    /// the same for equally named pairs of different projects), keeping the richest evidence
    /// (the T4 stage carries cosine), the highest priority, and the union of confirmed edges.
    /// Non-divergent families pass through untouched.</summary>
    public static IReadOnlyList<CloneFamily> MergeDivergent(IReadOnlyList<CloneFamily> families)
    {
        var result = new List<CloneFamily>();
        var byMembers = new Dictionary<(string, string), CloneFamily>();
        foreach (var f in families)
        {
            if (f.Kind != CloneKind.BehaviorDivergent)
            {
                result.Add(f);
                continue;
            }
            string a = MemberId.Of(f.Members[0]), b = MemberId.Of(f.Members[1]);
            var key = string.CompareOrdinal(a, b) <= 0 ? (a, b) : (b, a);
            if (!byMembers.TryGetValue(key, out var existing))
            {
                byMembers[key] = f;
                continue;
            }
            var evidence = (f.Evidence?.Cos ?? 0) > (existing.Evidence?.Cos ?? 0) ? f.Evidence : existing.Evidence;
            // Edges are undirected: (A,B) and (B,A) are the same pair (review-6da5e2d).
            var edges = (existing.Edges ?? []).Concat(f.Edges ?? [])
                .GroupBy(e => string.CompareOrdinal(e.A, e.B) <= 0 ? (e.A, e.B) : (e.B, e.A))
                .Select(g => g.OrderByDescending(e => e.Evidence?.Cos ?? 0).First())
                .ToList();
            byMembers[key] = existing with
            {
                Priority = Math.Max(existing.Priority, f.Priority),
                Evidence = evidence,
                EvidencePair = existing.EvidencePair ?? f.EvidencePair,
                Edges = edges,
            };
        }
        result.AddRange(byMembers.Values);
        return result;
    }

    private static bool IsGuardLike(ExtractedUnit u)
    {
        if (u.Info.TokenCount > 60 || u.Tokens.IsDefaultOrEmpty) return false;
        bool throwSeen = false, argException = false;
        foreach (var t in u.Tokens)
        {
            if (t.Text == "throw") throwSeen = true;
            else if (t.Text is "ArgumentNullException" or "ArgumentException" or "ArgumentOutOfRangeException")
                argException = true;
        }
        return throwSeen && argException;
    }

    /// <summary>Stable family key for baseline/SARIF: hash of sorted member symbol ids (line-independent).</summary>
    public static Hash128 FamilyFingerprint(List<ExtractedUnit> members)
    {
        var h = new XxHash128();
        foreach (var key in members.Select(m => m.Info.SymbolKey).OrderBy(x => x, StringComparer.Ordinal))
        {
            var bytes = Encoding.UTF8.GetBytes(key);
            h.Append(BitConverter.GetBytes(bytes.Length));
            h.Append(bytes);
        }
        return Hash128.FromBytes(h.GetHashAndReset());
    }

    /// <summary>§8 ranking: maxScore × log₂(1+tokens) × log₂(2+min(fanIn,cap)) × crossProjectBoost.
    /// log₂(2+fanIn) keeps uncalled methods (fanIn=0) at a neutral ×1; the fan-in cap stops small,
    /// popular clones from outranking large genuine duplicates.</summary>
    public static double ComputePriority(IReadOnlyList<ExtractedUnit> members, int fanIn, double maxScore, DetectionProfile? profile = null)
    {
        var p = profile ?? DetectionProfile.Default;
        double priority = maxScore
                          * Math.Log2(1 + members.Max(m => m.Info.TokenCount))
                          * Math.Log2(2 + Math.Min(fanIn, p.FanInCap))
                          * (members.Select(m => m.Info.ProjectName).Distinct(StringComparer.Ordinal).Count() > 1 ? 1.5 : 1.0);
        return Math.Round(priority, 1);
    }
}
