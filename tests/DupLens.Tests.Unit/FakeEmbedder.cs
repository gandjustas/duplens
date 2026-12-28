using DupLens.Core;

namespace DupLens.Tests.Unit;

internal sealed class FakeEmbedder(Dictionary<string, float[]> map) : IEmbedder
{
    public string ModelId => "fake:v1";
    public Task<float[]> EmbedAsync(string text, CancellationToken ct) => Task.FromResult(map[text]);
    public Task<IReadOnlyList<float[]>> EmbedBatchAsync(IReadOnlyList<string> texts, CancellationToken ct) =>
        Task.FromResult((IReadOnlyList<float[]>)texts.Select(t => map[t]).ToList());
}
