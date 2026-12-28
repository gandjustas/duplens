using DupLens.Core;

namespace DupLens.Embeddings;

/// <summary>Two vectors, by position, whose cosine reaches the requested threshold (A &lt; B).</summary>
public readonly record struct CandidatePair(int A, int B, double Cos);

/// <summary>Finds candidate pairs for T4 verification. DupLens uses exact implementations only: they return the same
/// pairs, in the same order and with the same cosine values, as <see cref="ReferenceSearch"/>.</summary>
public interface ICandidateSearch
{
    string Name { get; }

    /// <param name="vectors">Null entries take no part in the search.</param>
    /// <returns>Pairs with <see cref="SemanticMatcher.Cosine"/> ≥ <paramref name="minCos"/>, ordered by A, then B.</returns>
    IReadOnlyList<CandidatePair> Find(IReadOnlyList<float[]?> vectors, double minCos, CancellationToken ct);
}

/// <summary>Compares every pair with the double-precision cosine. Slow, but defines the right answer.</summary>
public sealed class ReferenceSearch : ICandidateSearch
{
    public string Name => "reference";

    public IReadOnlyList<CandidatePair> Find(IReadOnlyList<float[]?> vectors, double minCos, CancellationToken ct)
    {
        var pairs = new List<CandidatePair>();
        for (int i = 0; i < vectors.Count; i++)
        {
            ct.ThrowIfCancellationRequested();
            if (vectors[i] is not { } a) continue;
            for (int j = i + 1; j < vectors.Count; j++)
                if (vectors[j] is { } b && SemanticMatcher.Cosine(a, b) is var cos && cos >= minCos)
                    pairs.Add(new CandidatePair(i, j, cos));
        }
        return pairs;
    }
}
