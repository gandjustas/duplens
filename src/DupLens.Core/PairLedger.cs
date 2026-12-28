namespace DupLens.Core;

/// <summary>A pair confirmed as a clone. Exact-class pairs carry no evidence: hashes prove identity.</summary>
public sealed record ConfirmedPair(
    int A, int B, CloneKind Kind, CloneEvidence? Evidence = null, IReadOnlyList<FragmentPair>? Fragments = null);

/// <summary>A pair that passed the similarity gates but behaves differently.</summary>
public sealed record DivergentPair(
    int A, int B, CloneEvidence Evidence, string Difference, IReadOnlyList<FragmentPair>? Fragments = null);

/// <summary>Verification state of T1–T3 pairs. Verification is separate from component merging: a confirmed
/// pair is recorded even when both ends already sit in one family (review-48a3ede).</summary>
internal sealed class PairLedger(IReadOnlyList<ExtractedUnit> units, DetectionProfile profile)
{
    private readonly HashSet<(int, int)> _known = [];
    private readonly HashSet<(int, int)> _rejected = [];
    private readonly List<ConfirmedPair> _confirmed = [];
    private readonly List<DivergentPair> _divergent = [];

    public IReadOnlyList<ConfirmedPair> Confirmed => _confirmed;
    public IReadOnlyList<DivergentPair> Divergent => _divergent;
    public IReadOnlyCollection<(int A, int B)> Rejected => _rejected;

    private static (int, int) Key(int a, int b) => a < b ? (a, b) : (b, a);

    public void AddExact(int a, int b, CloneKind kind)
    {
        _known.Add(Key(a, b));
        _confirmed.Add(new ConfirmedPair(a, b, kind));
    }

    /// <summary>True when the pair is newly confirmed as T3; already decided pairs return false.</summary>
    public bool VerifyT3(int a, int b)
    {
        if (a == b || !_known.Add(Key(a, b))) return false;
        var ua = units[a];
        var ub = units[b];
        if (EvidenceOf(ua, ub) is not { } evidence) return Reject(a, b);

        var fragments = PairVerifier.MergeFragments(ua, ub);
        // Similar skeleton with different behavior is informational, not a clone.
        if (BehaviorDiff.Classify(ua.Behavior, ub.Behavior, out string difference) == BehaviorCompat.Different)
        {
            _divergent.Add(new DivergentPair(a, b, evidence, difference, fragments));
            return false;
        }
        _confirmed.Add(new ConfirmedPair(a, b, CloneKind.GappedT3, evidence, fragments));
        return true;
    }

    /// <summary>Similarity of a clone pair, zero for any other. Pairs that were not verified yet are checked without
    /// being recorded: a large family would otherwise list every one of them.</summary>
    public Func<int, int, double> Similarity()
    {
        var scores = _confirmed.ToDictionary(c => Key(c.A, c.B), c => c.Evidence?.Score ?? 1);
        return (a, b) => _known.Contains(Key(a, b)) ? scores.GetValueOrDefault(Key(a, b))
            : EvidenceOf(units[a], units[b]) is { } evidence &&
              BehaviorDiff.Classify(units[a].Behavior, units[b].Behavior) != BehaviorCompat.Different ? evidence.Score : 0;
    }

    /// <summary>Evidence of a pair that passes the T3 gates, behavior aside.</summary>
    private CloneEvidence? EvidenceOf(ExtractedUnit a, ExtractedUnit b)
    {
        if (PairVerifier.OverlapsInSameFile(a, b) ||
            (a.ContentSig != b.ContentSig && PairVerifier.ApiJaccard(a, b) < profile.ShapeOnlyApiGate)) return null;
        var evidence = PairVerifier.ComputeEvidence(a, b, profile);
        return PairVerifier.PassesT3Gate(evidence, profile) ? evidence : null;
    }

    private bool Reject(int a, int b)
    {
        _rejected.Add(Key(a, b));
        return false;
    }
}
