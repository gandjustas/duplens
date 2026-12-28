using System.Net.Http.Json;
using System.Text.Json;
using DupLens.Core;

namespace DupLens.Embeddings;

/// <summary>Ollama embedding backend (§7) over HTTP. Batch /api/embed, retry with backoff, timeout,
/// Matryoshka truncate to Dims + L2 renormalize. Health-check /api/tags; no auto-pull.</summary>
public sealed class OllamaEmbedder : IEmbedder, IDisposable
{
    private readonly HttpClient _http;
    private readonly string _model;
    private readonly int _dims;

    public OllamaEmbedder(string baseUrl, string model, int dims, TimeSpan? timeout = null)
    {
        _model = model;
        _dims = dims;
        _http = new HttpClient { BaseAddress = new Uri(baseUrl.TrimEnd('/') + "/"), Timeout = timeout ?? TimeSpan.FromSeconds(120) };
    }

    public string ModelId => $"ollama:{_model}@d{_dims}:v1";

    /// <summary>True if Ollama is reachable and the model is present. False → graceful degradation.</summary>
    public async Task<bool> HealthCheckAsync(CancellationToken ct) => await FindProblemAsync(ct) is null;

    /// <summary>Why the model cannot be used, or null when it can.</summary>
    public async Task<string?> FindProblemAsync(CancellationToken ct)
    {
        try
        {
            using var resp = await _http.GetAsync("api/tags", ct);
            if (!resp.IsSuccessStatusCode) return Strings.Ollama_Status.With((int)resp.StatusCode);
            using var doc = await JsonDocument.ParseAsync(await resp.Content.ReadAsStreamAsync(ct), cancellationToken: ct);
            bool present = doc.RootElement.TryGetProperty("models", out var models) && models.EnumerateArray()
                .Select(m => m.GetProperty("name").GetString()).Any(name => name == _model || (name?.StartsWith(_model + ":", StringComparison.Ordinal) ?? false));
            return present ? null : Strings.Ollama_NoModel.With(_model);
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            return Strings.Ollama_Unavailable.With(ex.Message.TrimEnd('.'));
        }
    }

    public async Task<float[]> EmbedAsync(string text, CancellationToken ct)
    {
        var batch = await EmbedBatchAsync(new[] { text }, ct);
        return batch[0];
    }

    public async Task<IReadOnlyList<float[]>> EmbedBatchAsync(IReadOnlyList<string> texts, CancellationToken ct)
    {
        if (texts.Count == 0) return Array.Empty<float[]>();
        var payload = new { model = _model, input = texts };
        Exception? last = null;
        for (int attempt = 0; attempt < 3; attempt++)
        {
            try
            {
                using var resp = await _http.PostAsJsonAsync("api/embed", payload, ct);
                resp.EnsureSuccessStatusCode();
                using var doc = await JsonDocument.ParseAsync(await resp.Content.ReadAsStreamAsync(ct), cancellationToken: ct);
                var embeddings = doc.RootElement.GetProperty("embeddings");
                var result = new List<float[]>(texts.Count);
                foreach (var emb in embeddings.EnumerateArray())
                {
                    var full = emb.EnumerateArray().Select(x => x.GetSingle()).ToArray();
                    var truncated = full.Length > _dims ? full[.._dims] : full;
                    result.Add(SemanticMatcher.Normalize(truncated));
                }
                return result;
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                last = ex;
                await Task.Delay(TimeSpan.FromMilliseconds(300 * (attempt + 1)), ct);
            }
        }
        throw new HttpRequestException($"Ollama embed failed after retries: {last?.Message}", last);
    }

    public void Dispose() => _http.Dispose();
}
