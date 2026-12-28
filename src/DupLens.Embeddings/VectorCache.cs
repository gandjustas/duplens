using Dapper;
using DupLens.Core;
using DupLens.Storage;

namespace DupLens.Embeddings;

/// <summary>Vector cache (§7): keyed by (canonical-text hash, model_id). Identical canonical text across
/// the solution is embedded once; a model/dims change (model_id) invalidates old vectors automatically.
/// SQLite plumbing comes from the shared SqliteStore base.</summary>
public sealed class VectorCache : SqliteStore
{
    /// <param name="dbPath">Null keeps the vectors only for this run.</param>
    public VectorCache(string? dbPath) : base(dbPath)
    {
        Exec("""
            CREATE TABLE IF NOT EXISTS embeddings(
              canonical_hash TEXT NOT NULL, model_id TEXT NOT NULL, dim INTEGER NOT NULL, vec BLOB NOT NULL,
              PRIMARY KEY(canonical_hash, model_id));
            CREATE TABLE IF NOT EXISTS embedding_models(model_id TEXT PRIMARY KEY, dim INTEGER NOT NULL);
            """);
    }

    public float[]? TryGet(string canonicalHashHex, string modelId) => Load(modelId, [canonicalHashHex]).GetValueOrDefault(canonicalHashHex);

    public void Put(string canonicalHashHex, string modelId, float[] vec) =>
        PutMany(modelId, [(canonicalHashHex, vec)]);

    /// <summary>The length of vectors the model really returns, which may be less than requested. Null until the first of them.</summary>
    public int? GetLength(string modelId) =>
        Db.QuerySingleOrDefault<int?>("SELECT dim FROM embedding_models WHERE model_id=@m AND typeof(dim)='integer' AND dim BETWEEN 1 AND 1000000", new { m = modelId });

    /// <summary>Stores a batch in one transaction.</summary>
    public void PutMany(string modelId, IEnumerable<(string Hash, float[] Vector)> vectors)
    {
        var rows = vectors.Select(x => new { h = x.Hash, m = modelId, d = x.Vector.Length, v = ToBytes(x.Vector) }).ToList();
        if (rows.Count == 0) return;
        using var tx = Db.BeginTransaction();
        Db.Execute("""
            INSERT INTO embeddings(canonical_hash,model_id,dim,vec) VALUES(@h,@m,@d,@v)
            ON CONFLICT(canonical_hash,model_id) DO UPDATE SET dim=@d, vec=@v
            """, rows, tx);
        Db.Execute("INSERT INTO embedding_models(model_id,dim) VALUES(@m,@d) ON CONFLICT(model_id) DO UPDATE SET dim=@d", rows[^1], tx);
        tx.Commit();
    }

    public void Clear() => Db.Execute("DELETE FROM embeddings");

    /// <summary>Stored vectors of the given texts. The index keeps vectors of every version of the code it has seen,
    /// so reading all of them would grow with its history. A damaged record counts as absent and is computed again:
    /// the search would silently find nothing for it.</summary>
    public Dictionary<string, float[]> Load(string modelId, IEnumerable<string> hashes, CancellationToken ct = default)
    {
        var dict = new Dictionary<string, float[]>(StringComparer.OrdinalIgnoreCase);
        foreach (string[] chunk in hashes.Chunk(500))
        {
            ct.ThrowIfCancellationRequested();
            Read(dict, Db.Query<EmbeddingRow>(Select + " AND canonical_hash IN @chunk", new { m = modelId, chunk }));
        }
        return dict;
    }

    public Dictionary<string, float[]> LoadAll(string modelId)
    {
        var dict = new Dictionary<string, float[]>(StringComparer.OrdinalIgnoreCase);
        Read(dict, Db.Query<EmbeddingRow>(Select, new { m = modelId }));
        return dict;
    }

    /// <summary>SQLite keeps a value of any type in any column, so the types are checked before they are read.</summary>
    private const string Select = "SELECT canonical_hash AS Hash, vec AS Vec FROM embeddings WHERE model_id=@m " +
        "AND typeof(canonical_hash)='text' AND typeof(dim)='integer' AND typeof(vec)='blob' AND dim>0 AND length(vec)=dim*4";

    private static void Read(Dictionary<string, float[]> into, IEnumerable<EmbeddingRow> rows)
    {
        foreach (var row in rows)
            if (FromBytes(row.Vec) is var vector && SemanticMatcher.IsComparable(vector)) into[row.Hash] = vector;
    }

    private sealed record EmbeddingRow(string Hash, byte[] Vec);

    private static byte[] ToBytes(float[] v)
    {
        var b = new byte[v.Length * sizeof(float)];
        Buffer.BlockCopy(v, 0, b, 0, b.Length);
        return b;
    }

    private static float[] FromBytes(byte[] b)
    {
        var v = new float[b.Length / sizeof(float)];
        Buffer.BlockCopy(b, 0, v, 0, b.Length);
        return v;
    }
}
