using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using DupLens.Core;

namespace DupLens.Embeddings;

/// <summary>
/// Exact search over the upper triangle of the similarity matrix. Vectors are normalized into one float
/// matrix and compared block by block, so both blocks stay in the CPU cache. Single precision only selects
/// pairs: the threshold is lowered by more than the largest rounding error, and every selected pair is
/// checked again with the double-precision reference cosine.
/// </summary>
public sealed class BlockedSearch(int? maxThreads = null) : ICandidateSearch
{
    private const int BlockRows = 128; // 128 rows × 256 floats = 128 KB, two blocks fit the L2 cache

    // Half of the logical processors: the two threads of a core share its vector units, so the rest gain little.
    private readonly int _threads = Math.Max(1, maxThreads ?? Environment.ProcessorCount / 2);

    public string Name => "blocked";

    /// <summary>Vectors and their normalized copy in the matrix; <see cref="long.MaxValue"/> when one array cannot hold it.</summary>
    public static long RequiredBytes(long count, int length) =>
        count * (length + Vector<float>.Count) > Array.MaxLength ? long.MaxValue : count * length * 2 * sizeof(float);

    public IReadOnlyList<CandidatePair> Find(IReadOnlyList<float[]?> vectors, double minCos, CancellationToken ct)
    {
        // The cosine of vectors of different length is defined as zero, so only equal lengths are compared.
        var groups = Enumerable.Range(0, vectors.Count).Where(i => vectors[i] is { Length: > 0 }).GroupBy(i => vectors[i]!.Length).ToList();
        if (groups.Exists(g => minCos <= Margin(g.Key)))
            return new ReferenceSearch().Find(vectors, minCos, ct); // nearly every pair qualifies, nothing to skip
        var pairs = new List<CandidatePair>();
        foreach (var group in groups)
            pairs.AddRange(FindEqualLength(vectors, group.ToArray(), group.Key, minCos, ct));
        pairs.Sort((x, y) => x.A != y.A ? x.A.CompareTo(y.A) : x.B.CompareTo(y.B));
        return pairs;
    }

    /// <summary>Upper bound of the single-precision error of a dot product of unit vectors, doubled.</summary>
    internal static double Margin(int length) => 2 * (length + 8) * Math.Pow(2, -24) + 1e-6;

    private List<CandidatePair> FindEqualLength(
        IReadOnlyList<float[]?> vectors, int[] rows, int length, double minCos, CancellationToken ct)
    {
        int stride = (length + Vector<float>.Count - 1) / Vector<float>.Count * Vector<float>.Count;
        var matrix = new float[(long)rows.Length * stride];
        Parallel.For(0, rows.Length, Options(ct), r =>
            SemanticMatcher.Normalize(vectors[rows[r]]!).CopyTo(matrix.AsSpan(r * stride)));

        float threshold = (float)(minCos - Margin(length));
        int blocks = (rows.Length + BlockRows - 1) / BlockRows;
        var found = new List<CandidatePair>[blocks];
        // The first rows of the triangle are the longest: hand them out one at a time.
        Parallel.For(0, blocks, Options(ct), first =>
        {
            var hits = new List<CandidatePair>();
            for (int second = first; second < blocks; second++)
            {
                ct.ThrowIfCancellationRequested();
                CompareBlocks(first * BlockRows, second * BlockRows, hits);
            }
            found[first] = hits;
        });
        return found.SelectMany(x => x).ToList();

        void CompareBlocks(int startA, int startB, List<CandidatePair> hits)
        {
            int endA = Math.Min(startA + BlockRows, rows.Length), endB = Math.Min(startB + BlockRows, rows.Length);
            Span<float> dots = stackalloc float[4];
            for (int a = startA; a < endA; a++)
            {
                int b = startA == startB ? a + 1 : startB;
                for (; b + 4 <= endB; b += 4)
                {
                    Dot4(matrix, a * stride, b * stride, stride, dots);
                    for (int k = 0; k < 4; k++)
                        if (dots[k] >= threshold) Check(a, b + k, hits);
                }
                for (; b < endB; b++)
                    if (Dot(matrix, a * stride, b * stride, stride) >= threshold) Check(a, b, hits);
            }
        }

        void Check(int a, int b, List<CandidatePair> hits)
        {
            double cos = SemanticMatcher.Cosine(vectors[rows[a]]!, vectors[rows[b]]!);
            if (cos >= minCos) hits.Add(new CandidatePair(rows[a], rows[b], cos));
        }
    }

    private ParallelOptions Options(CancellationToken ct) => new() { MaxDegreeOfParallelism = _threads, CancellationToken = ct };

    /// <summary>Dot products of one row with four consecutive rows.</summary>
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private static void Dot4(float[] matrix, int a, int b, int stride, Span<float> dots)
    {
        ref float x = ref Unsafe.Add(ref MemoryMarshal.GetArrayDataReference(matrix), a);
        ref float y0 = ref Unsafe.Add(ref MemoryMarshal.GetArrayDataReference(matrix), b);
        ref float y1 = ref Unsafe.Add(ref y0, stride);
        ref float y2 = ref Unsafe.Add(ref y1, stride);
        ref float y3 = ref Unsafe.Add(ref y2, stride);
        Vector<float> s0 = default, s1 = default, s2 = default, s3 = default;
        for (nuint i = 0; i < (nuint)stride; i += (nuint)Vector<float>.Count)
        {
            var v = Vector.LoadUnsafe(ref x, i);
            s0 = Vector.FusedMultiplyAdd(v, Vector.LoadUnsafe(ref y0, i), s0);
            s1 = Vector.FusedMultiplyAdd(v, Vector.LoadUnsafe(ref y1, i), s1);
            s2 = Vector.FusedMultiplyAdd(v, Vector.LoadUnsafe(ref y2, i), s2);
            s3 = Vector.FusedMultiplyAdd(v, Vector.LoadUnsafe(ref y3, i), s3);
        }
        dots[0] = Vector.Sum(s0);
        dots[1] = Vector.Sum(s1);
        dots[2] = Vector.Sum(s2);
        dots[3] = Vector.Sum(s3);
    }

    private static float Dot(float[] matrix, int a, int b, int stride)
    {
        ref float x = ref Unsafe.Add(ref MemoryMarshal.GetArrayDataReference(matrix), a);
        ref float y = ref Unsafe.Add(ref MemoryMarshal.GetArrayDataReference(matrix), b);
        Vector<float> sum = default;
        for (nuint i = 0; i < (nuint)stride; i += (nuint)Vector<float>.Count)
            sum = Vector.FusedMultiplyAdd(Vector.LoadUnsafe(ref x, i), Vector.LoadUnsafe(ref y, i), sum);
        return Vector.Sum(sum);
    }
}
