using DupLens.Core;
using DupLens.Roslyn;
using DupLens.Storage;

namespace DupLens.Tests.Integration;

[ParallelLimiter<MsBuildLimit>]
public sealed class IncrementalCacheTests : IDisposable
{
    private readonly CorpusCopy _corpus = new();

    [Test]
    public async Task WarmCacheHit_ThenIncrementalEdit()
    {
        string sln = _corpus.Solution;
        string db = _corpus.Index;
        var opts = new ScanOptions(sln);

        async Task<ScanResult> RunAsync()
        {
            await CorpusCopy.SettleAsync();
            using var cache = new SqliteUnitCache(db);
            var source = new CachedUnitSource(new RoslynUnitSource(), cache, ShapeNormalizer.Version);
            return await new Scanner(source).RunAsync(opts, CancellationToken.None);
        }

        var cold = await RunAsync();
        await Assert.That(cold.FromCache).IsFalse();
        await Assert.That(cold.Families).IsNotEmpty();

        var warm = await RunAsync();
        await Assert.That(warm.FromCache).IsTrue().Because(string.Join("; ", cold.LoadDiagnostics.TakeLast(2))); // nothing changed → whole-solution fast path, no MSBuild

        // Touch a source file (comment only → public API unchanged): incremental re-extract of that project.
        string orders = _corpus.File("src/SampleCorp.Core/Orders.cs");
        await File.AppendAllTextAsync(orders, "\n// touched for incremental test\n");
        var edited = await RunAsync();
        await Assert.That(edited.FromCache).IsFalse();
        await Assert.That(edited.LoaderUsed).IsEqualTo("msbuild-incremental");
        await Assert.That(edited.Families).IsNotEmpty();
    }

    [Test]
    public async Task ChangedUnitThresholds_InvalidatePerProjectCache()
    {
        string sln = _corpus.Solution;
        string db = _corpus.Index;

        async Task<ScanResult> RunAsync(ScanOptions opts)
        {
            await CorpusCopy.SettleAsync();
            using var cache = new SqliteUnitCache(db);
            var source = new CachedUnitSource(new RoslynUnitSource(), cache, ShapeNormalizer.Version);
            return await new Scanner(source).RunAsync(opts, CancellationToken.None);
        }

        var cold = await RunAsync(new ScanOptions(sln));
        await Assert.That(cold.Families).IsNotEmpty();
        var warm = await RunAsync(new ScanOptions(sln));
        await Assert.That(warm.FromCache).IsTrue();

        // Same files, higher size thresholds: the incremental path must re-extract,
        // not serve units extracted with the old thresholds.
        var strictSize = await RunAsync(new ScanOptions(sln, MinTokens: 1000, MinStatements: 1000));
        await Assert.That(strictSize.UnitsAnalyzed).IsEqualTo(0);
        await Assert.That(strictSize.Families).IsEmpty();
    }

    [Test]
    public async Task ChangedPreprocessorSymbols_InvalidatePerProjectCache()
    {
        // No .cs file changes: only the project file does, and it switches a whole method on.
        await File.AppendAllTextAsync(_corpus.File("src/SampleCorp.Core/Orders.cs"), """

            #if EXTRA
            public sealed class ExtraTotals
            {
                public decimal Sum(IEnumerable<OrderLine> lines)
                {
                    decimal total = 0m;
                    foreach (var line in lines)
                    {
                        if (line.Qty <= 0) { continue; }
                        total = total + line.Price * line.Qty;
                    }
                    return Math.Round(total, 2);
                }
            }
            #endif
            """);
        async Task<int> UnitsAsync()
        {
            using var cache = new SqliteUnitCache(_corpus.Index);
            var source = new CachedUnitSource(new RoslynUnitSource(), cache, ShapeNormalizer.Version);
            return (await new Scanner(source).RunAsync(new ScanOptions(_corpus.Solution), CancellationToken.None)).UnitsAnalyzed;
        }

        int before = await UnitsAsync();
        string project = _corpus.File("src/SampleCorp.Core/SampleCorp.Core.csproj");
        await File.WriteAllTextAsync(project, (await File.ReadAllTextAsync(project)).Replace("</Project>",
            "<PropertyGroup><DefineConstants>$(DefineConstants);EXTRA</DefineConstants></PropertyGroup></Project>", StringComparison.Ordinal));
        await Assert.That(await UnitsAsync()).IsEqualTo(before + 1);
    }

    public void Dispose() => _corpus.Dispose();
}
