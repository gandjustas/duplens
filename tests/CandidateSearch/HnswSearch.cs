using System.Diagnostics;
using DupLens.Core;
using DupLens.Embeddings;
using HNSW.Net;

namespace DupLens.CandidateSearchBench;

/// <summary>Approximate search: the nearest neighbours of every vector in an HNSW graph. A pair is lost when neither
/// end lists the other one, either because the graph walk missed it or because more than k vectors are closer.</summary>
internal sealed class HnswSearch(int neighbours, int breadth) : ICandidateSearch
{
    public string Name => $"hnsw k={neighbours} ef={breadth}";

    public IReadOnlyList<CandidatePair> Find(IReadOnlyList<float[]?> vectors, double minCos, CancellationToken ct)
    {
        int[] rows = Enumerable.Range(0, vectors.Count).Where(i => vectors[i] is { Length: > 0 }).ToArray();
        var units = rows.Select(r => SemanticMatcher.Normalize(vectors[r]!)).ToList();
        var graph = new SmallWorld<float[], float>(CosineDistance.SIMDForUnits, DefaultRandomGenerator.DisableThreading,
            new SmallWorldParameters { M = 16, LevelLambda = 1 / Math.Log(16), ConstructionPruning = 200, EfSearch = breadth }, threadSafe: true);
        var clock = Stopwatch.StartNew();
        int last = units.Count - Math.Min(1000, units.Count / 10);
        graph.AddItems(units.GetRange(0, last), null!);
        var built = clock.Elapsed;
        graph.AddItems(units.GetRange(last, units.Count - last), null!);
        Console.WriteLine($"  index {clock.Elapsed.TotalSeconds:F1} s, of them the last {units.Count - last} vectors {(clock.Elapsed - built).TotalMilliseconds:F0} ms");

        clock.Restart();
        var found = new HashSet<CandidatePair>[rows.Length];
        Parallel.For(0, rows.Length, new ParallelOptions { MaxDegreeOfParallelism = Math.Max(1, Environment.ProcessorCount / 2), CancellationToken = ct }, r =>
        {
            var pairs = found[r] = [];
            foreach (var hit in graph.KNNSearch(units[r], neighbours + 1, null!, ct))
            {
                if (hit.Id == r) continue;
                int a = rows[Math.Min(r, hit.Id)], b = rows[Math.Max(r, hit.Id)];
                double cos = SemanticMatcher.Cosine(vectors[a]!, vectors[b]!);
                if (cos >= minCos) pairs.Add(new CandidatePair(a, b, cos));
            }
        });
        Console.WriteLine($"  queries {clock.Elapsed.TotalSeconds:F1} s");
        return found.SelectMany(p => p).Distinct().OrderBy(p => ((long)p.A << 32) | (uint)p.B).ToList();
    }
}
