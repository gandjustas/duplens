using System.Collections.Concurrent;
using System.Diagnostics;

namespace DupLens.Core;

/// <summary>Per-stage wall-time accumulator for --verbose diagnostics. Process-wide; reset per scan.
/// Concurrent scopes on one stage sum their wall times (may exceed elapsed when parallelized).</summary>
public static class StageClock
{
    private static readonly ConcurrentDictionary<string, long> Ticks = new(StringComparer.Ordinal);

    public static void Reset() => Ticks.Clear();

    public static IDisposable Measure(string stage) => new Scope(stage);

    public static void Add(string stage, TimeSpan elapsed) =>
        Ticks.AddOrUpdate(stage, elapsed.Ticks, (_, t) => t + elapsed.Ticks);

    public static IReadOnlyList<(string Stage, TimeSpan Elapsed)> Snapshot() =>
        Ticks.Select(kv => (Stage: kv.Key, Elapsed: TimeSpan.FromTicks(kv.Value)))
            .OrderByDescending(x => x.Elapsed.Ticks).ToList();

    private sealed class Scope(string stage) : IDisposable
    {
        private readonly Stopwatch _sw = Stopwatch.StartNew();
        public void Dispose()
        {
            _sw.Stop();
            Add(stage, _sw.Elapsed);
        }
    }
}
