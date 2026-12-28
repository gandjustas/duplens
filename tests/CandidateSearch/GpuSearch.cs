using System.Diagnostics;
using DupLens.Core;
using DupLens.Embeddings;
using ILGPU;
using ILGPU.Runtime;
using ILGPU.Runtime.Cuda;
using ILGPU.Runtime.OpenCL;

namespace DupLens.CandidateSearchBench;

/// <summary>Exact search on a GPU: single precision selects pairs with a margin, the reference cosine decides on the CPU.
/// Needs vectors of one length and room for <see cref="MaxHits"/> selected pairs.</summary>
public sealed class GpuSearch : ICandidateSearch, IDisposable
{
    private const int BlockRows = 2048, MaxHits = 32_000_000;
    private readonly Context _context;
    private readonly Accelerator _device;
    private readonly Action<Index2D, ArrayView<float>, ArrayView<Pair>, ArrayView<int>, Block> _kernel;

    public GpuSearch()
    {
        var clock = Stopwatch.StartNew();
        _context = Context.Create(b => b.Cuda().OpenCL().Optimize(OptimizationLevel.O2));
        _device = _context.GetPreferredDevice(preferCPU: false).CreateAccelerator(_context);
        _kernel = _device.LoadAutoGroupedStreamKernel<Index2D, ArrayView<float>, ArrayView<Pair>, ArrayView<int>, Block>(Compare);
        string free = _device is CudaAccelerator cuda ? $", free {cuda.GetFreeMemory() >> 20} MB" : "";
        Console.WriteLine($"  {_device.AcceleratorType} {_device.Name}, memory {_device.MemorySize >> 20} MB{free}, start {clock.Elapsed.TotalSeconds:F2} s");
    }

    public string Name => "gpu";

    public IReadOnlyList<CandidatePair> Find(IReadOnlyList<float[]?> vectors, double minCos, CancellationToken ct)
    {
        int[] rows = Enumerable.Range(0, vectors.Count).Where(i => vectors[i] is { Length: > 0 }).ToArray();
        int length = vectors[rows[0]]!.Length;
        var matrix = new float[(long)rows.Length * length];
        for (int r = 0; r < rows.Length; r++)
            SemanticMatcher.Normalize(vectors[rows[r]]!).CopyTo(matrix.AsSpan(r * length));

        using var data = _device.Allocate1D(matrix);
        using var hits = _device.Allocate1D<Pair>(MaxHits);
        using var count = _device.Allocate1D<int>(1);
        count.MemSetToZero();
        float threshold = (float)(minCos - (2 * (length + 8) * Math.Pow(2, -24) + 1e-6)); // the margin of BlockedSearch
        for (int start = 0; start < rows.Length; start += BlockRows)
        {
            ct.ThrowIfCancellationRequested();
            int height = Math.Min(BlockRows, rows.Length - start);
            _kernel(new Index2D(rows.Length - start, height), data.View, hits.View, count.View, new Block(start, length, threshold));
            _device.Synchronize(); // keeps the desktop responsive and lets the search be cancelled
        }

        int found = count.GetAsArray1D()[0];
        if (found > MaxHits) throw new InvalidOperationException($"{found} selected pairs do not fit the buffer.");
        var selected = new Pair[found];
        if (found > 0) hits.View.SubView(0, found).CopyToCPU(selected);
        return selected.AsParallel()
            .Select(p => new CandidatePair(rows[p.A], rows[p.B], SemanticMatcher.Cosine(vectors[rows[p.A]]!, vectors[rows[p.B]]!)))
            .Where(p => p.Cos >= minCos).OrderBy(p => ((long)p.A << 32) | (uint)p.B).ToList();
    }

    public void Dispose()
    {
        _device.Dispose();
        _context.Dispose();
    }

    private static void Compare(Index2D index, ArrayView<float> matrix, ArrayView<Pair> hits, ArrayView<int> count, Block block)
    {
        // X is the long side: CUDA limits the other one to 65,535.
        if (index.X <= index.Y) return;
        int a = block.Start + index.Y, b = block.Start + index.X;
        long rowA = (long)a * block.Length, rowB = (long)b * block.Length;
        float dot = 0;
        for (int i = 0; i < block.Length; i++) dot += matrix[rowA + i] * matrix[rowB + i];
        if (dot < block.Threshold) return;
        int slot = Atomic.Add(ref count[0], 1);
        if (slot < hits.Length) hits[slot] = new Pair(a, b);
    }

    // ILGPU generates code outside this assembly that uses both types.
    public readonly record struct Pair(int A, int B);

    public readonly record struct Block(int Start, int Length, float Threshold);
}
