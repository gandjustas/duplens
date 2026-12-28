using System.Collections.Immutable;
using System.IO.Compression;
using System.IO.Hashing;
using System.Text.Json;
using Dapper;
using DupLens.Core;

namespace DupLens.Storage;

/// <summary>
/// Whole-solution fingerprint granularity (since M0). If nothing changed (files + project assets +
/// extraction options + normalizer version), units are served from SQLite and MSBuild is skipped entirely.
/// Schema v2 (M1) adds the content signature and verification features (tokens, subtree bag,
/// winnowing fingerprints, API set) as compressed blobs. Two-level (file / semantic-context)
/// invalidation arrives in M2 per the architecture doc.
/// </summary>
public sealed class SqliteUnitCache : SqliteStore
{
    private const string SchemaVersion = "18";

    /// <summary>What is saved of a batch besides its units.</summary>
    private static readonly string[] BatchKeys = ["confirmed", "batch_meta", "source_files", "project_files", "load_inputs", "project_refs", "linked_sources"];

    public SqliteUnitCache(string dbPath) : base(dbPath)
    {
        using var tx = Db.BeginTransaction(); // two processes may replace an old schema at once
        Exec("CREATE TABLE IF NOT EXISTS meta(key TEXT PRIMARY KEY, value TEXT NOT NULL);");
        if (GetMeta("schema_version") is { } v && v != SchemaVersion)
            Exec("DROP TABLE IF EXISTS unit_features; DROP TABLE IF EXISTS units; DROP TABLE IF EXISTS projects; DELETE FROM meta;");
        Exec("""
            CREATE TABLE IF NOT EXISTS units(
              id INTEGER PRIMARY KEY AUTOINCREMENT,
              file_path TEXT NOT NULL, project TEXT NOT NULL, tfm TEXT NOT NULL,
              symbol_key TEXT NOT NULL, kind INTEGER NOT NULL, owner_type TEXT NOT NULL, name TEXT NOT NULL,
              start_offset INTEGER, end_offset INTEGER, start_line INTEGER, end_line INTEGER,
              token_count INTEGER, stmt_count INTEGER, is_test INTEGER,
              raw_hash TEXT NOT NULL, shape_hash TEXT NOT NULL, shape_p_hash TEXT NOT NULL,
              content_sig TEXT NOT NULL, is_template INTEGER NOT NULL, canonical_hash TEXT NOT NULL DEFAULT '',
              behavior_sig TEXT NOT NULL DEFAULT '', walk_sig TEXT NOT NULL DEFAULT '',
              owner_hash TEXT NOT NULL, owner_tokens INTEGER NOT NULL);
            CREATE INDEX IF NOT EXISTS ix_units_shape ON units(shape_hash);
            CREATE TABLE IF NOT EXISTS unit_features(
              unit_id INTEGER PRIMARY KEY REFERENCES units(id),
              tokens BLOB, subtrees BLOB, fps BLOB, api BLOB, refs BLOB, canonical BLOB, behavior BLOB);
            CREATE TABLE IF NOT EXISTS projects(
              name TEXT PRIMARY KEY, tfm TEXT NOT NULL, semantic_key TEXT NOT NULL,
              public_api_hash TEXT NOT NULL, file_hashes TEXT NOT NULL, is_test INTEGER NOT NULL,
              files_analyzed INTEGER NOT NULL,
              units BLOB NOT NULL);
            """);
        SetMeta("schema_version", SchemaVersion);
        tx.Commit();
    }

    public string? GetMeta(string key) =>
        Db.QuerySingleOrDefault<string?>("SELECT value FROM meta WHERE key=@k", new { k = key });

    private void SetMeta(string key, string value) =>
        Db.Execute("INSERT INTO meta(key,value) VALUES(@k,@v) ON CONFLICT(key) DO UPDATE SET value=@v",
            new { k = key, v = value });

    /// <summary>The last saved scan without its units.</summary>
    public SavedScan GetSavedScan()
    {
        using var snapshot = Snapshot();
        if (GetMeta("batch_meta") is not { } json) return SavedScan.None;
        return new SavedScan(GetMeta("fingerprint"), GetPaths("source_files"), GetPaths("project_files"), GetPaths("load_inputs"),
            JsonSerializer.Deserialize<BatchMeta>(json)?.LoadIssues ?? []);
    }

    private List<string> GetPaths(string key)
    {
        var json = GetMeta(key);
        return json is null ? [] : JsonSerializer.Deserialize<List<string>>(json) ?? [];
    }

    public UnitBatch? TryLoad(string fingerprint, string normalizerVersion)
    {
        using var snapshot = Snapshot();
        if (GetMeta("fingerprint") != fingerprint) return null;
        if (GetMeta("normalizer_version") != normalizerVersion || GetMeta("confirmed") != "1") return null;
        var metaJson = GetMeta("batch_meta");
        if (metaJson is null) return null;
        var meta = JsonSerializer.Deserialize<BatchMeta>(metaJson);
        if (meta is null) return null;

        var rows = ReadUnits();
        if (GetMeta("units_checksum") != UnitsChecksum(rows)) throw new InvalidDataException(Strings.Cache_UnitsChecksum);
        var units = rows.AsParallel().AsOrdered().Select(ToUnit).ToList(); // unpacking takes most of the time

        IReadOnlyDictionary<string, IReadOnlyList<string>>? projRefs = null;
        if (GetMeta("project_refs") is { } prJson &&
            JsonSerializer.Deserialize<Dictionary<string, List<string>>>(prJson) is { } pr)
            projRefs = pr.ToDictionary(kv => kv.Key, kv => (IReadOnlyList<string>)kv.Value, StringComparer.OrdinalIgnoreCase);

        IReadOnlyDictionary<string, IReadOnlyList<string>>? linkedSources = null;
        if (GetMeta("linked_sources") is { } lsJson &&
            JsonSerializer.Deserialize<Dictionary<string, List<string>>>(lsJson) is { } ls)
            linkedSources = ls.ToDictionary(kv => kv.Key, kv => (IReadOnlyList<string>)kv.Value, StringComparer.OrdinalIgnoreCase);

        return new UnitBatch(units, meta.Files, meta.Projects, meta.Loader, true, meta.Warnings, meta.Diagnostics, projRefs, linkedSources, meta.LoadIssues,
            GetPaths("project_files"), GetPaths("source_files"), GetPaths("load_inputs"));
    }

    /// <summary>Another process may save its scan between two queries. Inside a transaction all of them see the same one,
    /// and with WAL neither side waits for the other.</summary>
    private Microsoft.Data.Sqlite.SqliteTransaction Snapshot() => Db.BeginTransaction(deferred: true);

    private List<UnitRow> ReadUnits() =>
        Db.Query<UnitRow>("""
            SELECT u.file_path AS FilePath, u.project AS Project, u.tfm AS Tfm, u.symbol_key AS SymbolKey,
                   u.kind AS Kind, u.owner_type AS OwnerType, u.name AS Name,
                   u.start_offset AS StartOffset, u.end_offset AS EndOffset,
                   u.start_line AS StartLine, u.end_line AS EndLine,
                   u.token_count AS TokenCount, u.stmt_count AS StmtCount, u.is_test AS IsTest,
                   u.raw_hash AS RawHash, u.shape_hash AS ShapeHash, u.shape_p_hash AS ShapePHash,
                   u.content_sig AS ContentSig, u.is_template AS IsTemplate, u.canonical_hash AS CanonicalHash,
                   u.behavior_sig AS BehaviorSig, u.walk_sig AS WalkSig, u.owner_hash AS OwnerHash, u.owner_tokens AS OwnerTokens,
                   f.tokens AS Tokens, f.subtrees AS Subtrees, f.fps AS Fps,
                   f.api AS Api, f.refs AS Refs, f.canonical AS Canonical, f.behavior AS Behavior
            FROM units u LEFT JOIN unit_features f ON f.unit_id = u.id ORDER BY u.id
            """).ToList();

    /// <summary>SQLite does not notice a lost or altered record, and a scan with fewer methods would pass for clean code.
    /// Rows are hashed as they are read, so the sum taken after writing holds for every later reading.</summary>
    private string UnitsChecksum(IEnumerable<UnitRow> rows) => Checksum(BatchKeys.Select(GetMeta).Concat<object?>(rows));

    private static string ProjectsChecksum(IEnumerable<ProjectRow> rows) => Checksum(rows.OrderBy(r => r.Name, StringComparer.Ordinal));

    /// <summary>JSON takes every column, also one added later, and does not depend on the culture.</summary>
    private static string Checksum(IEnumerable<object?> rows)
    {
        var hash = new XxHash128();
        foreach (object? row in rows) hash.Append(JsonSerializer.SerializeToUtf8Bytes(row));
        return Convert.ToHexString(hash.GetHashAndReset());
    }

    private static ExtractedUnit ToUnit(UnitRow r)
    {
        var info = new UnitInfo(r.FilePath, r.Project, r.Tfm, r.SymbolKey, (UnitKind)r.Kind, r.OwnerType, r.Name,
            (int)r.StartOffset, (int)r.EndOffset, (int)r.StartLine, (int)r.EndLine, (int)r.TokenCount, (int)r.StmtCount, r.IsTest != 0);
        return new ExtractedUnit(info,
            Hash128.ParseHex(r.RawHash),
            Hash128.ParseHex(r.ShapeHash),
            Hash128.ParseHex(r.ShapePHash),
            ContentSig: Hash128.ParseHex(r.ContentSig),
            Tokens: UnpackArray<NormToken>(r.Tokens),
            SubtreeBag: UnpackArray<string>(r.Subtrees).Select(Hash128.ParseHex).ToImmutableArray(),
            Fps: UnpackArray<WinnowFingerprint>(r.Fps),
            ApiSet: UnpackArray<string>(r.Api),
            Refs: UnpackArray<SymbolRef>(r.Refs),
            CanonicalText: r.Canonical is { } cb ? UnpackObj<string>(cb) ?? "" : "",
            IsFrameworkTemplate: r.IsTemplate != 0,
            CanonicalHash: r.CanonicalHash is { Length: 32 } ch ? Hash128.ParseHex(ch) : default,
            Behavior: UnpackArray<string>(r.Behavior),
            BehaviorSig: r.BehaviorSig is { Length: 32 } bs ? Hash128.ParseHex(bs) : default,
            WalkSig: r.WalkSig is { Length: 32 } ws ? Hash128.ParseHex(ws) : default,
            OwnerHash: Hash128.ParseHex(r.OwnerHash), OwnerTokens: (int)r.OwnerTokens);
    }

    /// <param name="confirmed">False for a result that may be an accident: it is kept to compare the next scan with, not to be served.</param>
    public void Save(string fingerprint, UnitBatch batch, string normalizerVersion, bool confirmed = true)
    {
        using var tx = Db.BeginTransaction();
        Db.Execute("DELETE FROM unit_features; DELETE FROM units;", transaction: tx);

        var features = new List<FeatureRow>();
        foreach (var u in batch.Units)
        {
            long id = Db.ExecuteScalar<long>("""
                INSERT INTO units(file_path,project,tfm,symbol_key,kind,owner_type,name,
                  start_offset,end_offset,start_line,end_line,token_count,stmt_count,is_test,
                  raw_hash,shape_hash,shape_p_hash,content_sig,canonical_hash,is_template,behavior_sig,walk_sig,owner_hash,owner_tokens)
                VALUES(@FilePath,@Project,@Tfm,@SymbolKey,@Kind,@OwnerType,@Name,@StartOffset,@EndOffset,@StartLine,@EndLine,@TokenCount,@StmtCount,@IsTest,@RawHash,@ShapeHash,@ShapePHash,@ContentSig,@CanonicalHash,@IsTemplate,@BehaviorSig,@WalkSig,@OwnerHash,@OwnerTokens);
                SELECT last_insert_rowid();
                """,
                new
                {
                    u.Info.FilePath, Project = u.Info.ProjectName, u.Info.Tfm, u.Info.SymbolKey, u.Info.Kind, u.Info.OwnerType, u.Info.Name,
                    u.Info.StartOffset, u.Info.EndOffset, u.Info.StartLine, u.Info.EndLine, u.Info.TokenCount, StmtCount = u.Info.StatementCount, u.Info.IsTest,
                    RawHash = u.RawTokenHash.ToHex(), ShapeHash = u.ShapeHash.ToHex(), ShapePHash = u.ShapeHashP.ToHex(),
                    ContentSig = u.ContentSig.ToHex(), CanonicalHash = u.CanonicalHash.ToHex(), IsTemplate = u.IsFrameworkTemplate,
                    BehaviorSig = u.BehaviorSig.ToHex(), WalkSig = u.WalkSig.ToHex(), OwnerHash = u.OwnerHash.ToHex(), u.OwnerTokens,
                }, tx);

            var subtreeHex = u.SubtreeBag.IsDefaultOrEmpty
                ? ImmutableArray<string>.Empty
                : u.SubtreeBag.Select(h => h.ToHex()).ToImmutableArray();
            features.Add(new FeatureRow(id,
                PackArray(u.Tokens), PackArray(subtreeHex), PackArray(u.Fps), PackArray(u.ApiSet), PackArray(u.Refs),
                string.IsNullOrEmpty(u.CanonicalText) ? null : PackObj(u.CanonicalText),
                PackArray(u.Behavior)));
        }

        Db.Execute("""
            INSERT INTO unit_features(unit_id,tokens,subtrees,fps,api,refs,canonical,behavior)
            VALUES(@Id,@Tokens,@Subtrees,@Fps,@Api,@Refs,@Canonical,@Behavior)
            """, features, tx);

        SetMeta("fingerprint", fingerprint);
        SetMeta("normalizer_version", normalizerVersion);
        SetMeta("batch_meta", JsonSerializer.Serialize(new BatchMeta(
            batch.FilesAnalyzed, batch.ProjectsAnalyzed, batch.LoaderUsed, batch.Warnings, batch.LoadDiagnostics, batch.LoadIssues)));
        SetMeta("source_files", JsonSerializer.Serialize(batch.SourceFiles ?? []));
        SetMeta("project_files", JsonSerializer.Serialize(batch.ProjectFiles ?? []));
        SetMeta("load_inputs", JsonSerializer.Serialize(batch.LoadInputs ?? []));
        SetMeta("confirmed", confirmed ? "1" : "0");
        SetMeta("project_refs", JsonSerializer.Serialize(batch.ProjectReferences));
        SetMeta("linked_sources", JsonSerializer.Serialize(batch.LinkedSources));
        SetMeta("units_checksum", UnitsChecksum(ReadUnits()));
        tx.Commit();
    }

    /// <summary>Drops cached units, including per-project entries. Embedding vectors stay: they are keyed by content.</summary>
    public void Clear() =>
        Db.Execute("DELETE FROM unit_features; DELETE FROM units; DELETE FROM projects; DELETE FROM meta WHERE key IN ('fingerprint','confirmed','batch_meta','source_files','project_files','load_inputs','project_refs','linked_sources','units_checksum','projects_checksum');");

    public (long Units, long Bytes) Stats()
    {
        long units = Db.ExecuteScalar<long>("SELECT COUNT(*) FROM units");
        long bytes = Db.ExecuteScalar<long>("SELECT page_count * page_size FROM pragma_page_count(), pragma_page_size()");
        return (units, bytes);
    }

    private static byte[] Gzip(byte[] json)
    {
        using var ms = new MemoryStream();
        using (var gz = new GZipStream(ms, CompressionLevel.Optimal, leaveOpen: true))
            gz.Write(json);
        return ms.ToArray();
    }

    private static byte[] Gunzip(byte[] blob)
    {
        using var ms = new MemoryStream(blob);
        using var gz = new GZipStream(ms, CompressionMode.Decompress);
        using var outMs = new MemoryStream();
        gz.CopyTo(outMs);
        return outMs.ToArray();
    }

    private static byte[]? PackArray<T>(ImmutableArray<T> arr) =>
        arr.IsDefaultOrEmpty ? null : Gzip(JsonSerializer.SerializeToUtf8Bytes(arr));

    private static ImmutableArray<T> UnpackArray<T>(byte[]? blob) =>
        blob is null ? [] : JsonSerializer.Deserialize<ImmutableArray<T>>(Gunzip(blob));

    // ---- M2 WS3: per-project incremental cache (§9) ----

    private List<ProjectRow> ReadProjects() =>
        Db.Query<ProjectRow>("""
            SELECT name AS Name, tfm AS Tfm, semantic_key AS SemanticKey, public_api_hash AS PublicApiHash,
                   file_hashes AS FileHashes, is_test AS IsTest, files_analyzed AS FilesAnalyzed, units AS Units
            FROM projects
            """).ToList();

    public Dictionary<string, ProjectCacheEntry> LoadProjects()
    {
        using var snapshot = Snapshot();
        var dict = new Dictionary<string, ProjectCacheEntry>(StringComparer.OrdinalIgnoreCase);
        var rows = ReadProjects();
        if (rows.Count > 0 && GetMeta("projects_checksum") != ProjectsChecksum(rows)) throw new InvalidDataException(Strings.Cache_ProjectsChecksum);
        foreach (var r in rows)
        {
            var fileHashes = JsonSerializer.Deserialize<Dictionary<string, string>>(r.FileHashes) ?? new(StringComparer.Ordinal);
            var units = UnpackObj<List<ExtractedUnit>>(r.Units) ?? [];
            dict[r.Name] = new ProjectCacheEntry(r.Name, r.Tfm, r.SemanticKey, r.PublicApiHash, fileHashes, r.IsTest != 0, units, (int)r.FilesAnalyzed);
        }
        return dict;
    }

    public void SaveProjects(IEnumerable<ProjectCacheEntry> entries)
    {
        using var tx = Db.BeginTransaction();
        Db.Execute("DELETE FROM projects", transaction: tx);
        Db.Execute("""
            INSERT INTO projects(name,tfm,semantic_key,public_api_hash,file_hashes,is_test,files_analyzed,units)
            VALUES(@Name,@Tfm,@SemanticKey,@PublicApiHash,@FileHashes,@IsTest,@FilesAnalyzed,@Units)
            """,
            entries.Select(e => new
            {
                e.Name, e.Tfm, e.SemanticKey, e.PublicApiHash,
                FileHashes = JsonSerializer.Serialize(e.FileHashes),
                e.IsTest,
                e.FilesAnalyzed,
                Units = PackObj(e.Units.Select(NormalizeArrays).ToList()),
            }), tx);
        SetMeta("projects_checksum", ProjectsChecksum(ReadProjects()));
        tx.Commit();
    }

    private static readonly JsonSerializerOptions UnitJson = new()
    {
        Converters = { new Hash128JsonConverter(), new System.Text.Json.Serialization.JsonStringEnumConverter() },
    };

    /// <summary>Default ImmutableArray fields throw on JSON serialization — materialize them as empty.</summary>
    private static ExtractedUnit NormalizeArrays(ExtractedUnit u) => u with
    {
        Tokens = u.Tokens.IsDefault ? [] : u.Tokens,
        SubtreeBag = u.SubtreeBag.IsDefault ? [] : u.SubtreeBag,
        Fps = u.Fps.IsDefault ? [] : u.Fps,
        ApiSet = u.ApiSet.IsDefault ? [] : u.ApiSet,
        Refs = u.Refs.IsDefault ? [] : u.Refs,
        Behavior = u.Behavior.IsDefault ? [] : u.Behavior,
    };

    private static byte[] PackObj<T>(T value) => Gzip(JsonSerializer.SerializeToUtf8Bytes(value, UnitJson));

    private static T? UnpackObj<T>(byte[] blob) => JsonSerializer.Deserialize<T>(Gunzip(blob), UnitJson);

    private sealed record BatchMeta(int Files, int Projects, string Loader,
        IReadOnlyList<string> Warnings, IReadOnlyList<string> Diagnostics, IReadOnlyList<LoadIssue>? LoadIssues);

    private sealed record UnitRow(
        string FilePath, string Project, string Tfm, string SymbolKey, long Kind, string OwnerType, string Name,
        long StartOffset, long EndOffset, long StartLine, long EndLine, long TokenCount, long StmtCount, long IsTest,
        string RawHash, string ShapeHash, string ShapePHash, string ContentSig, long IsTemplate, string CanonicalHash,
        string BehaviorSig, string WalkSig, string OwnerHash, long OwnerTokens,
        byte[]? Tokens, byte[]? Subtrees, byte[]? Fps, byte[]? Api, byte[]? Refs, byte[]? Canonical, byte[]? Behavior);

    private sealed record FeatureRow(long Id, byte[]? Tokens, byte[]? Subtrees, byte[]? Fps, byte[]? Api, byte[]? Refs, byte[]? Canonical, byte[]? Behavior);

    private sealed record ProjectRow(string Name, string Tfm, string SemanticKey, string PublicApiHash, string FileHashes, long IsTest, long FilesAnalyzed, byte[] Units);
}

/// <summary>What the next scan needs to know about the last one to tell whether it still holds.</summary>
/// <param name="Sources">All of them, including those where nothing was worth comparing.</param>
/// <param name="Projects">Loaded projects, wherever MSBuild found them.</param>
/// <param name="LoadInputs">Other files the load depends on (<see cref="LoadState"/>).</param>
public sealed record SavedScan(string? Fingerprint, IReadOnlyList<string> Sources, IReadOnlyList<string> Projects,
    IReadOnlyList<string> LoadInputs, IReadOnlyList<LoadIssue> Issues)
{
    public static SavedScan None { get; } = new(null, [], [], [], []);
}

/// <summary>Cached per-project extraction result (§9): semantic key + public-API hash + file hashes + units.</summary>
public sealed record ProjectCacheEntry(
    string Name,
    string Tfm,
    string SemanticKey,
    string PublicApiHash,
    IReadOnlyDictionary<string, string> FileHashes,
    bool IsTest,
    IReadOnlyList<ExtractedUnit> Units,
    int FilesAnalyzed = 0);
