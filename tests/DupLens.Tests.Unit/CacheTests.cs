using System.Collections.Immutable;
using DupLens.Core;
using DupLens.Storage;

namespace DupLens.Tests.Unit;

public sealed class CacheTests : IDisposable
{
    private readonly string _dbPath = Path.Combine(Path.GetTempPath(), $"duplens-test-{Guid.NewGuid():N}.db");

    private static UnitBatch MakeBatch()
    {
        var info = new UnitInfo("/src/A.cs", "P", "net10.0", "M:P.T.F", UnitKind.Method, "P.T", "F",
            10, 200, 3, 12, 42, 7, false);
        var unit = new ExtractedUnit(info, new Hash128(1, 2), new Hash128(3, 4), new Hash128(5, 6),
            IsFrameworkTemplate: true, Behavior: ["D|Decl LAssign", "S|Return"], BehaviorSig: new Hash128(7, 8), WalkSig: new Hash128(9, 10),
            OwnerHash: new Hash128(11, 12), OwnerTokens: 140);
        return new UnitBatch([unit], 1, 1, "msbuild", false, ["w1"], ["d1"],
            new Dictionary<string, IReadOnlyList<string>> { ["P"] = ["Q"] }, new Dictionary<string, IReadOnlyList<string>> { ["P"] = ["/shared"] },
            [new LoadIssue(LoadIssueKind.LoaderFallback, "l1")], ["/src/P.csproj"], ["/src/A.cs", "/src/NoUnits.cs"], ["/lib/B.dll"]);
    }

    /// <summary>A field forgotten by the cache makes a warm scan differ from a cold one.</summary>
    [Test]
    public async Task SaveLoad_KeepsEveryFieldOfTheBatch()
    {
        using var cache = new SqliteUnitCache(_dbPath);
        var batch = MakeBatch();
        await Assert.That(typeof(UnitBatch).GetProperties().Where(p => p.GetValue(batch) is null).Select(p => p.Name))
            .IsEquivalentTo([nameof(UnitBatch.BuildOutputs)]); // needed only to choose the files to watch, before saving
        cache.Save("fp1", batch, "v1");
        static string Text(UnitBatch b) => System.Text.Json.JsonSerializer.Serialize(b with { Units = [], FromCache = false });
        await Assert.That(Text(cache.TryLoad("fp1", "v1")!)).IsEqualTo(Text(batch));
    }

    /// <summary>A damaged index costs time, not the scan.</summary>
    [Test]
    [Arguments("UPDATE unit_features SET behavior = x'00'")]
    [Arguments("UPDATE units SET raw_hash = 'zz'")]
    [Arguments("UPDATE units SET start_line = 'zz'")]
    [Arguments("UPDATE meta SET value = '{' WHERE key = 'batch_meta'")]
    [Arguments("UPDATE meta SET value = '{' WHERE key = 'project_files'")]
    // Nothing fails to read here, but fewer methods would pass for clean code.
    [Arguments("PRAGMA foreign_keys = OFF; DELETE FROM units")]
    [Arguments("PRAGMA foreign_keys = OFF; DELETE FROM units WHERE id = (SELECT MIN(id) FROM units)")]
    [Arguments("DELETE FROM unit_features")]
    [Arguments("DELETE FROM unit_features WHERE unit_id = (SELECT MIN(unit_id) FROM unit_features)")]
    [Arguments("UPDATE unit_features SET behavior = NULL")]
    [Arguments("UPDATE units SET token_count = 1")]
    [Arguments("UPDATE meta SET value = replace(value, 'l1', 'l2') WHERE key = 'batch_meta'")]
    [Arguments("DELETE FROM meta WHERE key = 'project_refs'")]
    public async Task DamagedIndex_IsAnalyzedAgain(string damage)
    {
        string dir = Path.Combine(Path.GetTempPath(), "duplens-damage-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            await File.WriteAllTextAsync(Path.Combine(dir, "A.slnx"), "<Solution />");
            using var cache = new SqliteUnitCache(_dbPath);
            var batch = MakeBatch();
            batch = batch with { Units = [batch.Units[0], batch.Units[0] with { Info = batch.Units[0].Info with { SymbolKey = "M:P.T.G" } }] };
            using var source = new CachedUnitSource(new FixedSource(batch), cache, "v");
            Task<UnitBatch> RunAsync() => source.ExtractAsync(new ScanOptions(dir), CancellationToken.None);
            await RunAsync();
            await Assert.That((await RunAsync()).FromCache).IsTrue();
            await using (var other = new Microsoft.Data.Sqlite.SqliteConnection($"Data Source={_dbPath}"))
            {
                await other.OpenAsync();
                await using var command = other.CreateCommand();
                command.CommandText = damage;
                await Assert.That(await command.ExecuteNonQueryAsync()).IsGreaterThan(0);
            }
            var repaired = await RunAsync();
            await Assert.That(repaired.FromCache).IsFalse();
            await Assert.That(repaired.Units.Count).IsEqualTo(2);
            await Assert.That(repaired.LoadDiagnostics.Any(d => d.Contains("cache", StringComparison.Ordinal))).IsTrue();
            await Assert.That((await RunAsync()).FromCache).IsTrue();
        }
        finally { Directory.Delete(dir, recursive: true); }
    }

    /// <summary>Parallel CI jobs may share an index. A reader must see one saved scan as a whole: units of another one come
    /// with a checksum of their own, so nothing else would tell.</summary>
    [Test]
    public async Task ReaderBesideWriter_SeesOneScanAsAWhole()
    {
        using var reader = new SqliteUnitCache(_dbPath);
        using var writer = new SqliteUnitCache(_dbPath);
        var one = MakeBatch();
        var two = one with { Units = [one.Units[0], one.Units[0] with { Info = one.Units[0].Info with { SymbolKey = "M:P.T.G" } }] };
        ProjectCacheEntry Entry(string name, UnitBatch batch) =>
            new(name, "net10.0", "key", "api", new Dictionary<string, string>(StringComparer.Ordinal), false, batch.Units);
        void Write(string fingerprint, UnitBatch batch)
        {
            writer.Save(fingerprint, batch, "v");
            writer.SaveProjects([Entry("P", batch), Entry("Q" + batch.Units.Count, batch)]);
        }

        Write("one", one);
        using var stop = new CancellationTokenSource();
        var writing = Task.Run(() =>
        {
            for (int i = 0; !stop.IsCancellationRequested; i++) Write(i % 2 == 0 ? "two" : "one", i % 2 == 0 ? two : one);
        });
        int found = 0, wrong = 0;
        var watch = System.Diagnostics.Stopwatch.StartNew();
        try
        {
            while (found < 300 && watch.Elapsed < TimeSpan.FromSeconds(20))
            {
                try
                {
                    if (reader.TryLoad("one", "v") is { } batch)
                    {
                        found++;
                        if (batch.Units.Count != 1) wrong++;
                    }
                    reader.LoadProjects();
                }
                catch (InvalidDataException) { wrong++; }
            }
        }
        finally
        {
            await stop.CancelAsync();
            await writing;
        }
        await Assert.That(found).IsGreaterThan(0);
        await Assert.That(wrong).IsEqualTo(0);
    }

    /// <summary>The same without luck: the other scan is saved exactly between two queries of the reader.</summary>
    [Test]
    [Arguments("FROM units")]
    [Arguments("projects_checksum")]
    [Arguments("project_files")]
    public async Task ScanSavedBetweenTwoQueries_IsNotMixedIn(string query)
    {
        using var reader = new SqliteUnitCache(_dbPath);
        using var writer = new SqliteUnitCache(_dbPath);
        var one = MakeBatch();
        var two = one with { Units = [one.Units[0], one.Units[0] with { Info = one.Units[0].Info with { SymbolKey = "M:P.T.G" } }], ProjectFiles = ["/src/Q.csproj"] };
        void Write(string fingerprint, UnitBatch batch)
        {
            writer.Save(fingerprint, batch, "v");
            writer.SaveProjects(batch.Units.Select((u, i) => new ProjectCacheEntry("P" + i, "net10.0", "key", "api", new Dictionary<string, string>(StringComparer.Ordinal), false, [u])));
        }
        Write("one", one);
        int saved = 0;
        var connection = (Microsoft.Data.Sqlite.SqliteConnection)typeof(SqliteStore)
            .GetProperty("Db", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!.GetValue(reader)!;
        SQLitePCL.raw.sqlite3_trace(connection.Handle, (_, sql) =>
        {
            // Something is read before each of these.
            if (saved == 0 && sql.Contains(query, StringComparison.Ordinal))
            {
                saved++;
                Write("two", two);
            }
        }, null);
        if (query == "FROM units") await Assert.That(reader.TryLoad("one", "v")!.Units.Count).IsEqualTo(1);
        else if (query == "project_files")
        {
            var scan = reader.GetSavedScan();
            await Assert.That((scan.Fingerprint, scan.Projects.Single())).IsEqualTo(("one", "/src/P.csproj"));
        }
        else await Assert.That(reader.LoadProjects().Count).IsEqualTo(1);
        await Assert.That(saved).IsEqualTo(1);
        SQLitePCL.raw.sqlite3_trace(connection.Handle, (SQLitePCL.strdelegate_trace?)null, null);
        await Assert.That(reader.TryLoad("one", "v")).IsNull();
        await Assert.That(reader.LoadProjects().Count).IsEqualTo(2);
    }

    /// <summary>The first scan learns about a linked file only from the loader. The second one must not repeat the work for that,
    /// unless the file was edited in between: the result may describe the old text.</summary>
    [Test]
    [Arguments(false, false)]
    [Arguments(true, false)]
    [Arguments(false, true)]
    public async Task SecondScan_IsServedFromTheCache_UnlessSomethingChangedDuringTheFirst(bool linkedChanged, bool ownChanged)
    {
        string dir = Path.Combine(Path.GetTempPath(), "duplens-second-" + Guid.NewGuid().ToString("N"));
        string own = Path.Combine(dir, "app", "A.cs"), linked = Path.Combine(dir, "elsewhere", "Linked.cs");
        foreach (string file in new[] { own, linked })
        {
            Directory.CreateDirectory(Path.GetDirectoryName(file)!);
            await File.WriteAllTextAsync(file, "class A;");
            File.SetLastWriteTimeUtc(file, DateTime.UtcNow.AddHours(-1));
        }
        try
        {
            await File.WriteAllTextAsync(Path.Combine(dir, "app", "A.slnx"), "<Solution />");
            using var cache = new SqliteUnitCache(_dbPath);
            int scans = 0;
            using var source = new CachedUnitSource(new FixedSource(MakeBatch() with { SourceFiles = [own, linked] }, () =>
            {
                if (scans++ > 0) return;
                if (linkedChanged) File.WriteAllText(linked, "class B;");
                if (ownChanged) File.WriteAllText(own, "class B;");
            }), cache, "v");
            Task<UnitBatch> RunAsync() => source.ExtractAsync(new ScanOptions(Path.Combine(dir, "app")), CancellationToken.None);
            await RunAsync();
            await Assert.That((await RunAsync()).FromCache).IsEqualTo(!linkedChanged && !ownChanged);
            await Assert.That((await RunAsync()).FromCache).IsTrue();
        }
        finally { Directory.Delete(dir, recursive: true); }
    }

    /// <summary>Each repair leaves sources and projects as they were.</summary>
    [Test]
    [Arguments("lib/Known.dll")]                         // a reference or a generator the load did not find
    [Arguments("lib/Hinted.dll")]                        // named by HintPath only
    [Arguments("obj/project.assets.json")]               // restore
    [Arguments("artifacts/obj/App/project.assets.json")] // restore with UseArtifactsOutput
    [Arguments("packages/b/1.0.0/b.1.0.0.nupkg.sha512")]         // restore brings back a deleted package and leaves its own files alone
    [Arguments("rules/App.ruleset")]                     // named in the message
    [Arguments(".dotnet/sdk/99.0.100/dotnet.dll")]       // a new SDK
    public async Task IncompleteLoad_IsServedUntilSomethingMayHaveRepairedIt(string repair)
    {
        string dir = NewSolution();
        try
        {
            var incomplete = MakeBatch() with
            {
                LoadIssues = [new LoadIssue(LoadIssueKind.UnresolvedReferences, $"App.csproj: no '..{Path.DirectorySeparatorChar}{Path.GetFileName(dir)}/rules/App.ruleset'", "App")],
                ProjectFiles = [Path.Combine(dir, "App.csproj")],
                LoadInputs = [Path.Combine(dir, "lib", "Known.dll"), Path.Combine(dir, "artifacts", "obj", "App", "debug", "App.dll")],
            };
            using var cache = new SqliteUnitCache(_dbPath);
            using var source = new CachedUnitSource(new FixedSource(incomplete), cache, "v");
            Task<UnitBatch> RunAsync() => source.ExtractAsync(new ScanOptions(Path.Combine(dir, "A.slnx")), CancellationToken.None);
            await Assert.That((await RunAsync()).FromCache).IsFalse();
            var cached = await RunAsync();
            await Assert.That(cached.FromCache).IsTrue();
            await Assert.That(cached.LoadIssues!.Count).IsEqualTo(1);
            await Assert.That(cached.LoadDiagnostics[^1]).Contains("cache clear");

            string file = Path.Combine(dir, repair);
            Directory.CreateDirectory(Path.GetDirectoryName(file)!);
            await File.WriteAllTextAsync(file, "");
            File.SetLastWriteTimeUtc(file, new DateTime(2020, 1, 1, 0, 0, 0, DateTimeKind.Utc)); // as in a package
            await Assert.That((await RunAsync()).FromCache).IsFalse();
        }
        finally { Directory.Delete(dir, recursive: true); }
    }

    /// <summary>A locked file leaves no trace once it is free, so one failure proves nothing.</summary>
    [Test]
    public async Task FailureOfMsBuild_CountsWhenItRepeats()
    {
        string dir = NewSolution();
        try
        {
            UnitBatch Failed(string message) => MakeBatch() with { LoadIssues = [new LoadIssue(LoadIssueKind.WorkspaceFailure, message)] };
            var results = new Queue<UnitBatch>([Failed("locked"), Failed("no rule set"), Failed("no rule set")]);
            using var cache = new SqliteUnitCache(_dbPath);
            using var source = new CachedUnitSource(new FixedSource(() => results.Dequeue()), cache, "v");
            Task<UnitBatch> RunAsync() => source.ExtractAsync(new ScanOptions(Path.Combine(dir, "A.slnx")), CancellationToken.None);
            for (int run = 0; run < 3; run++) await Assert.That((await RunAsync()).FromCache).IsFalse();
            await Assert.That((await RunAsync()).LoadIssues!.Single().Message).IsEqualTo("no rule set");

            // The rule set is there, and the complete result replaces the other one.
            await File.WriteAllTextAsync(Path.Combine(dir, "Code.cs"), "class C;");
            results.Enqueue(MakeBatch() with { LoadIssues = [] });
            await Assert.That((await RunAsync()).FromCache).IsFalse();
            var complete = await RunAsync();
            await Assert.That(complete.FromCache).IsTrue();
            await Assert.That(complete.LoadIssues!).IsEmpty();
            await Assert.That(complete.LoadDiagnostics).IsEquivalentTo(MakeBatch().LoadDiagnostics);
        }
        finally { Directory.Delete(dir, recursive: true); }
    }

    /// <summary>The same message proves something only about the same code: not about another solution of a shared index, not
    /// about edited code and not beside other failures.</summary>
    [Test]
    [Arguments("another solution")]
    [Arguments("edited code")]
    [Arguments("fewer failures")]
    public async Task FailureUnderOtherConditions_ProvesNothing(string difference)
    {
        string first = NewSolution(), second = difference == "another solution" ? NewSolution() : first;
        try
        {
            UnitBatch Failed(params string[] messages) => MakeBatch() with { LoadIssues = messages.Select(m => new LoadIssue(LoadIssueKind.WorkspaceFailure, m)).ToList() };
            var results = new Queue<UnitBatch>([difference == "fewer failures" ? Failed("x", "y") : Failed("x"), Failed("x"), MakeBatch() with { LoadIssues = [] }]);
            using var cache = new SqliteUnitCache(_dbPath);
            using var source = new CachedUnitSource(new FixedSource(() => results.Dequeue()), cache, "v");
            Task<UnitBatch> RunAsync(string dir) => source.ExtractAsync(new ScanOptions(Path.Combine(dir, "A.slnx")), CancellationToken.None);
            await RunAsync(first);
            if (difference == "edited code") await File.WriteAllTextAsync(Path.Combine(first, "Code.cs"), "class C;");
            await RunAsync(second);
            var repaired = await RunAsync(second);
            await Assert.That(repaired.FromCache).IsFalse();
            await Assert.That(repaired.LoadIssues!).IsEmpty();
        }
        finally
        {
            Directory.Delete(first, recursive: true);
            if (second != first) Directory.Delete(second, recursive: true);
        }
    }

    /// <summary>A complete load may break again without any edit. An installed SDK does not break it.</summary>
    [Test]
    [Arguments("lib/Used.dll", null, false)]
    [Arguments("lib/Used.dll", "other", false)] // the same size and time
    [Arguments("obj/project.assets.json", null, false)]
    [Arguments("obj/project.assets.json", "other", false)]
    [Arguments("packages/b/1.0.0/b.1.0.0.nupkg.sha512", null, false)]
    [Arguments("obj/ref/Used.dll", null, false)]
    [Arguments("obj/ref/Used.dll", "other", false)]
    [Arguments("obj/Debug/App.dll", "other", true)]            // a build of the same sources
    [Arguments("obj/Debug/App.AssemblyInfo.cs", "other", true)] // changes with every commit
    [Arguments("obj/Debug/Proto.cs", "other", false)]
    [Arguments(".dotnet/sdk/99.0.100/dotnet.dll", "other", true)]
    public async Task CompleteLoad_IsServedWhileItsDependenciesAreThere(string file, string? text, bool served)
    {
        string dir = NewSolution();
        try
        {
            string[] files = ["lib/Used.dll", "obj/ref/Used.dll", "obj/project.assets.json", "packages/b/1.0.0/b.1.0.0.nupkg.sha512", "obj/Debug/App.dll", "obj/Debug/App.AssemblyInfo.cs", "obj/Debug/Proto.cs"];
            foreach (string path in files.Select(f => Path.Combine(dir, f)))
            {
                Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                await File.WriteAllTextAsync(path, "first");
            }
            await Task.Delay(100);
            var batch = MakeBatch() with { LoadIssues = [], ProjectFiles = [Path.Combine(dir, "App.csproj")], BuildOutputs = [Path.Combine(dir, "obj/Debug/App.dll")],
                LoadInputs = files.Where(f => !f.Contains("nupkg", StringComparison.Ordinal) && !f.EndsWith(".json", StringComparison.Ordinal) && !f.EndsWith("App.dll", StringComparison.Ordinal)).Select(f => Path.Combine(dir, f)).ToList() };
            using var cache = new SqliteUnitCache(_dbPath);
            using var source = new CachedUnitSource(new FixedSource(batch), cache, "v");
            Task<UnitBatch> RunAsync() => source.ExtractAsync(new ScanOptions(Path.Combine(dir, "A.slnx")), CancellationToken.None);
            await RunAsync();
            await Assert.That((await RunAsync()).FromCache).IsTrue();

            string changed = Path.Combine(dir, file);
            Directory.CreateDirectory(Path.GetDirectoryName(changed)!);
            var time = File.GetLastWriteTimeUtc(changed);
            if (text is null) File.Delete(changed);
            else
            {
                await File.WriteAllTextAsync(changed, text);
                File.SetLastWriteTimeUtc(changed, time);
            }
            await Assert.That((await RunAsync()).FromCache).IsEqualTo(served);
        }
        finally { Directory.Delete(dir, recursive: true); }
    }

    /// <summary>The result may describe either state, and the next scan would take the new one for the known.</summary>
    [Test]
    [Arguments("obj/project.assets.json")]
    [Arguments(".dotnet/sdk/99.0.100/dotnet.dll")]
    public async Task RepairDuringTheScan_IsNotMissed(string repair)
    {
        string dir = NewSolution();
        try
        {
            string file = Path.Combine(dir, repair);
            int scans = 0;
            var batch = MakeBatch() with { ProjectFiles = [Path.Combine(dir, "App.csproj")], LoadIssues = [new LoadIssue(LoadIssueKind.UnresolvedReferences, "x")] };
            using var cache = new SqliteUnitCache(_dbPath);
            using var source = new CachedUnitSource(new FixedSource(() =>
            {
                if (scans++ > 0) return batch;
                Directory.CreateDirectory(Path.GetDirectoryName(file)!);
                File.WriteAllText(file, "");
                return batch;
            }), cache, "v");
            Task<UnitBatch> RunAsync() => source.ExtractAsync(new ScanOptions(Path.Combine(dir, "A.slnx")), CancellationToken.None);
            await RunAsync();
            await Task.Delay(200);
            await Assert.That((await RunAsync()).FromCache).IsFalse();
            await Assert.That((await RunAsync()).FromCache).IsTrue();
        }
        finally { Directory.Delete(dir, recursive: true); }
    }

    /// <summary>Nothing to watch means nothing to trust.</summary>
    [Test]
    [Arguments("$(Unknown)/A.dll", "")]
    [Arguments("lib/A.dll", "<PropertyGroup><ReferencePath>c:/libs</ReferencePath></PropertyGroup>")]
    public async Task IncompleteLoad_WithAssembliesInUnknownPlaces_IsNotKept(string hint, string more)
    {
        string dir = NewSolution(hint, more);
        try
        {
            var batch = MakeBatch() with { ProjectFiles = [Path.Combine(dir, "App.csproj")] };
            using var cache = new SqliteUnitCache(_dbPath);
            using var source = new CachedUnitSource(new FixedSource(batch), cache, "v");
            Task<UnitBatch> RunAsync() => source.ExtractAsync(new ScanOptions(Path.Combine(dir, "A.slnx")), CancellationToken.None);
            await RunAsync();
            var second = await RunAsync();
            await Assert.That(second.FromCache).IsFalse();
            await Assert.That(second.LoadDiagnostics[^1]).Contains("not saved");
        }
        finally { Directory.Delete(dir, recursive: true); }
    }

    private static string NewSolution(string hint = "lib\\Hinted.dll", string more = "")
    {
        string dir = Path.Combine(Path.GetTempPath(), "duplens-load-" + Guid.NewGuid().ToString("N"));
        foreach (string folder in new[] { "obj", "artifacts/obj/App" }) Directory.CreateDirectory(Path.Combine(dir, folder));
        File.WriteAllText(Path.Combine(dir, "A.slnx"), "<Solution><Project Path=\"App.csproj\" /></Solution>");
        File.WriteAllText(Path.Combine(dir, "App.csproj"), $"<Project>{more}<ItemGroup><Reference Include=\"H\"><HintPath>{hint}</HintPath></Reference></ItemGroup></Project>");
        File.WriteAllText(Path.Combine(dir, "obj", "project.nuget.cache"),
            System.Text.Json.JsonSerializer.Serialize(new { expectedPackageFiles = new[] { Path.Combine(dir, "packages", "b", "1.0.0", "b.1.0.0.nupkg.sha512") } }));
        Thread.Sleep(100); // these files are older than the scan
        return dir;
    }

    private sealed class FixedSource(Func<UnitBatch> next) : IUnitSource
    {
        public FixedSource(UnitBatch batch, Action? during = null) : this(() =>
        {
            during?.Invoke();
            return batch;
        }) { }

        public Task<UnitBatch> ExtractAsync(ScanOptions options, CancellationToken ct) => Task.FromResult(next());
    }

    [Test]
    public async Task SaveLoad_RoundtripsUnitsAndMeta()
    {
        using var cache = new SqliteUnitCache(_dbPath);
        var batch = MakeBatch();
        cache.Save("fp1", batch, "v1");

        var loaded = cache.TryLoad("fp1", "v1");
        await Assert.That(loaded).IsNotNull();
        await Assert.That(loaded!.FromCache).IsTrue();
        await Assert.That(loaded.FilesAnalyzed).IsEqualTo(batch.FilesAnalyzed);
        await Assert.That(loaded.LoaderUsed).IsEqualTo(batch.LoaderUsed);
        await Assert.That(loaded.Warnings.SequenceEqual(batch.Warnings)).IsTrue();

        var u = loaded.Units.Single();
        await Assert.That(u.IsFrameworkTemplate).IsTrue();
        await Assert.That(u.Info).IsEqualTo(batch.Units[0].Info);
        await Assert.That(u.RawTokenHash).IsEqualTo(batch.Units[0].RawTokenHash);
        await Assert.That(u.ShapeHash).IsEqualTo(batch.Units[0].ShapeHash);
        await Assert.That(u.ShapeHashP).IsEqualTo(batch.Units[0].ShapeHashP);
        await Assert.That(batch.Units[0].Behavior.SequenceEqual(u.Behavior)).IsTrue();
        await Assert.That(u.BehaviorSig).IsEqualTo(batch.Units[0].BehaviorSig);
        await Assert.That(u.WalkSig).IsEqualTo(batch.Units[0].WalkSig);
        await Assert.That((u.OwnerHash, u.OwnerTokens)).IsEqualTo((batch.Units[0].OwnerHash, batch.Units[0].OwnerTokens));
    }

    [Test]
    public async Task FingerprintOrVersionMismatch_Invalidates()
    {
        using var cache = new SqliteUnitCache(_dbPath);
        cache.Save("fp1", MakeBatch(), "v1");
        await Assert.That(cache.TryLoad("fp2", "v1")).IsNull();
        await Assert.That(cache.TryLoad("fp1", "v2")).IsNull();
    }

    [Test]
    public async Task Clear_RemovesUnits()
    {
        using var cache = new SqliteUnitCache(_dbPath);
        cache.Save("fp1", MakeBatch(), "v1");
        cache.Clear();
        await Assert.That(cache.TryLoad("fp1", "v1")).IsNull();
        await Assert.That(cache.Stats().Units).IsEqualTo(0);
    }

    [Test]
    public async Task SaveLoad_RoundtripsM1Features()
    {
        var info = new UnitInfo("/src/A.cs", "P", "net10.0", "M:P.T.F", UnitKind.Method, "P.T", "F",
            10, 200, 3, 12, 42, 7, false);
        var unit = new ExtractedUnit(info, new Hash128(1, 2), new Hash128(3, 4), new Hash128(5, 6),
            new Hash128(7, 8),
            ImmutableArray.Create(new NormToken(1, "a", 0), new NormToken(2, "b", 1)),
            ImmutableArray.Create(new Hash128(9, 10), new Hash128(11, 12)),
            ImmutableArray.Create(new WinnowFingerprint(99, 0)),
            ImmutableArray.Create("call:X"));
        var batch = new UnitBatch([unit], 1, 1, "msbuild", false, [], []);

        using var cache = new SqliteUnitCache(_dbPath);
        cache.Save("fp", batch, "v");
        var u = cache.TryLoad("fp", "v")!.Units.Single();
        await Assert.That(u.ContentSig).IsEqualTo(unit.ContentSig);
        await Assert.That(unit.Tokens.SequenceEqual(u.Tokens)).IsTrue();
        await Assert.That(unit.SubtreeBag.SequenceEqual(u.SubtreeBag)).IsTrue();
        await Assert.That(unit.Fps.SequenceEqual(u.Fps)).IsTrue();
        await Assert.That(unit.ApiSet.SequenceEqual(u.ApiSet)).IsTrue();
    }

    /// <summary>Without the reason a full analysis on every run looks like an ordinary slow scan.</summary>
    [Test]
    public async Task FailedIncrementalAnalysis_IsExplained()
    {
        string dir = Path.Combine(Path.GetTempPath(), "duplens-fallback-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            await File.WriteAllTextAsync(Path.Combine(dir, "A.slnx"), "<Solution />");
            using var cache = new SqliteUnitCache(_dbPath);
            using var source = new CachedUnitSource(new BrokenIncrementalSource(), cache, "v");
            var batch = await source.ExtractAsync(new ScanOptions(dir), CancellationToken.None);
            await Assert.That(batch.LoaderUsed).IsEqualTo("full");
            await Assert.That(batch.LoadDiagnostics.Single()).Contains("no build host");
            var warm = await source.ExtractAsync(new ScanOptions(dir), CancellationToken.None);
            await Assert.That(warm.FromCache).IsTrue();
            await Assert.That(warm.LoadDiagnostics).IsEmpty();
        }
        finally { Directory.Delete(dir, recursive: true); }
    }

    private sealed class BrokenIncrementalSource : IIncrementalSource
    {
        public Task<UnitBatch> ExtractAsync(ScanOptions options, CancellationToken ct) => Task.FromResult(new UnitBatch([], 0, 0, "full", false, [], []));
        public Task<SolutionMetadata> GetMetadataAsync(ScanOptions opts, CancellationToken ct) => throw new InvalidOperationException("no build host");
        public Task<ProjectUnits> ExtractProjectAsync(string projectName, ScanOptions opts, CancellationToken ct) => throw new NotSupportedException();
        public void Dispose() { }
    }

    public void Dispose()
    {
        try { File.Delete(_dbPath); } catch { /* best effort */ }
    }
}
