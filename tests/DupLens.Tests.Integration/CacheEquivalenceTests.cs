using DupLens.Core;

namespace DupLens.Tests.Integration;

/// <summary>The cache must never change results: after switching any option, a cached scan equals a
/// scan without the cache.</summary>
[ParallelLimiter<MsBuildLimit>]
public sealed class CacheEquivalenceTests : IDisposable
{
    private readonly CorpusCopy _corpus = new();

    public static IEnumerable<(string Name, Func<ScanOptions, ScanOptions> Change)> Variants() =>
    [
        ("exclude", o => o with { Excludes = ["**/Invoicing.cs"] }),
        ("tests-exclude", o => o with { Tests = TestsMode.Exclude }),
        ("tests-include", o => o with { Tests = TestsMode.Include }),
        ("min-tokens", o => o with { MinTokens = 70, MinStatements = 100 }),
        ("project", o => o with { Projects = ["*.Core"] }),
        ("semantic", o => o with { Semantic = true }),
    ];

    [Test]
    [MethodDataSource(nameof(Variants))]
    public async Task SwitchingAnOption_MatchesUncachedScan(string name, Func<ScanOptions, ScanOptions> change)
    {
        _corpus.AddProject("SampleCorp.Tests", (await File.ReadAllTextAsync(_corpus.File("src/SampleCorp.Core/Invoicing.cs")))
            .Replace("namespace SampleCorp.Core;", "namespace SampleCorp.Tests; public sealed record OrderLine(string Sku, decimal Price, int Qty);", StringComparison.Ordinal));
        var defaults = new ScanOptions(_corpus.Solution);
        var changed = change(defaults);
        string expectedDefaults = Describe(await _corpus.ScanCoreAsync(defaults, cached: false));
        string expected = Describe(await _corpus.ScanCoreAsync(changed, cached: false));

        // default → changed → changed again (warm) → back to default
        await Assert.That(Describe(await _corpus.ScanCoreAsync(defaults, cached: true))).IsEqualTo(expectedDefaults).Because(name);
        await Assert.That(Describe(await _corpus.ScanCoreAsync(changed, cached: true))).IsEqualTo(expected).Because(name);
        var warm = await _corpus.ScanCoreAsync(changed, cached: true);
        await Assert.That(warm.FromCache).IsTrue();
        await Assert.That(Describe(warm)).IsEqualTo(expected).Because(name);
        await Assert.That(Describe(await _corpus.ScanCoreAsync(defaults, cached: true))).IsEqualTo(expectedDefaults).Because(name);
    }

    /// <summary>The method is short, so only the size of the copied type speaks for sharing it. A part of a partial type is no proof.</summary>
    [Test]
    [Arguments("", RefactoringAction.ShareType)]
    [Arguments("partial ", RefactoringAction.KeepSeparate)]
    public async Task CopiedType_IsRecognized_AlsoFromTheCache(string modifier, RefactoringAction expected)
    {
        foreach (string project in new[] { "Copy.One", "Copy.Two" })
            _corpus.AddProject(project, $$"""
                namespace {{project}};
                public sealed {{modifier}}class Slots
                {
                    private readonly Dictionary<string, int> _slots = new(StringComparer.Ordinal);
                    public int Count => _slots.Count;
                    public bool IsEmpty => _slots.Count == 0;
                    public void Clear() => _slots.Clear();
                    public bool Has(string key) => _slots.ContainsKey(key);
                    public int Take(string key)
                    {
                        if (!_slots.TryGetValue(key, out int slot)) slot = _slots.Count + 1;
                        _slots[key] = slot;
                        return slot * 2;
                    }
                }
                """);
        for (int run = 0; run < 3; run++) // without the cache, cold, warm
        {
            var result = await _corpus.ScanCoreAsync(new ScanOptions(_corpus.Solution), cached: run > 0);
            var family = result.Families.Single(f => f.Members.Any(m => m.Info.Name == "Take"));
            await Assert.That(family.Kind).IsEqualTo(CloneKind.ExactT1);
            await Assert.That(family.Advice!.Action).IsEqualTo(expected);
        }
    }

    /// <summary>An edit of a library changes what an untouched project calls. The incremental scan must notice it.</summary>
    [Test]
    [Arguments("public int Get() => 1;", "public long Get() => 1;")]
    [Arguments("class Part : OldBase", "class Part : NewBase")]
    [Arguments("internal int Hidden() => 1;", "internal long Hidden() => 1;")]
    [Arguments("public int Pick(long x)", "[System.Runtime.CompilerServices.OverloadResolutionPriority(1)] public int Pick(long x)")]
    public async Task ChangedLibraryApi_IsSeenByUntouchedProjects(string before, string after)
    {
        _corpus.Write("src/SampleCorp.Core/Library.cs", """
            [assembly: System.Runtime.CompilerServices.InternalsVisibleTo("SampleCorp.App")]
            namespace SampleCorp.Core;
            public class OldBase { public int Run() => 1; }
            public class NewBase { public int Run() => 1; }
            public class Part : OldBase { public int Get() => 1; internal int Hidden() => 1; public int Pick(int x) => 1; public int Pick(long x) => 2; }
            """);
        _corpus.Write("src/SampleCorp.App/Client.cs", """
            using SampleCorp.Core;
            namespace SampleCorp.App;
            public static class Client
            {
                private static int Show(int x) => x + 1;
                private static int Show(long x) => 2;
                public static int Use(Part part)
                {
                    int sum = Show(part.Get());
                    sum += Show(part.Hidden());
                    sum += part.Run() + part.Pick(1);
                    for (int i = 0; i < 10; i++) sum += i * sum;
                    return sum;
                }
            }
            """);
        await AssertEditReachesClientAsync(before, after);
    }

    /// <summary>App sees Core only through Middle, whose own API does not change.</summary>
    [Test]
    public async Task ChangedApiOfAnIndirectDependency_IsSeen()
    {
        _corpus.Write("src/SampleCorp.Core/Library.cs", "namespace SampleCorp.Core; public class Part { public int Get() => 1; }");
        _corpus.AddProject("SampleCorp.Middle", "namespace SampleCorp.Middle; public class Holder { public SampleCorp.Core.Part Part { get; } = new(); }");
        _corpus.Edit("src/SampleCorp.Middle/SampleCorp.Middle.csproj", "</Project>",
            "<ItemGroup><ProjectReference Include=\"..\\SampleCorp.Core\\SampleCorp.Core.csproj\" /></ItemGroup></Project>");
        _corpus.Edit("src/SampleCorp.App/SampleCorp.App.csproj", "SampleCorp.Core", "SampleCorp.Middle");
        _corpus.Write("src/SampleCorp.App/Client.cs", """
            namespace SampleCorp.App;
            public static class Client
            {
                private static int Show(int x) => x + 1;
                private static int Show(long x) => 2;
                public static int Use(SampleCorp.Middle.Holder holder)
                {
                    int sum = Show(holder.Part.Get());
                    for (int i = 0; i < 10; i++) sum += i * sum;
                    return sum;
                }
            }
            """);
        await _corpus.RestoreAsync(); // dependencies of dependencies come from the restore
        await AssertEditReachesClientAsync("public int Get", "public long Get");
    }

    /// <summary>The graph follows MSBuild: conditions are evaluated and imported files are read.</summary>
    [Test]
    public async Task ProjectReferences_AreEvaluated()
    {
        _corpus.AddProject("SampleCorp.Unused", "namespace SampleCorp.Unused; public class A;");
        _corpus.AddProject("SampleCorp.Imported", "namespace SampleCorp.Imported; public class B;");
        _corpus.Edit("src/SampleCorp.App/SampleCorp.App.csproj", "</Project>",
            "<ItemGroup Condition=\"'$(Never)' == 'yes'\"><ProjectReference Include=\"..\\SampleCorp.Unused\\SampleCorp.Unused.csproj\" /></ItemGroup></Project>");
        _corpus.Write("src/SampleCorp.App/Directory.Build.targets",
            "<Project><ItemGroup><ProjectReference Include=\"..\\SampleCorp.Imported\\SampleCorp.Imported.csproj\" /></ItemGroup></Project>");
        var opened = await Task.Run(() => Roslyn.SolutionLoader.OpenAsync(new ScanOptions(_corpus.Solution), CancellationToken.None));
        using var workspace = opened.Workspace;
        await Assert.That(string.Join(',', opened.Projects.Single(p => p.Name == "SampleCorp.App").ProjectReferences.Order(StringComparer.Ordinal)))
            .IsEqualTo("SampleCorp.Core,SampleCorp.Imported");
    }

    /// <summary>The reference is computed by MSBuild, so only the previous load knows where the library lies.</summary>
    [Test]
    public async Task NewFileInAProjectFoundByMsBuild_IsSeen()
    {
        _corpus.Edit("src/SampleCorp.App/SampleCorp.App.csproj", "..\\SampleCorp.Core\\SampleCorp.Core.csproj", "$(CoreDir)SampleCorp.Core.csproj");
        _corpus.Edit("src/SampleCorp.App/SampleCorp.App.csproj", "<OutputType>", "<CoreDir>$(MSBuildThisFileDirectory)../SampleCorp.Core/</CoreDir><OutputType>");
        var app = new ScanOptions(_corpus.File("src/SampleCorp.App/SampleCorp.App.csproj"));
        ScanResult before;
        do before = await _corpus.ScanCoreAsync(app, cached: true); while (!before.FromCache);
        await Assert.That(before.ProjectsAnalyzed).IsEqualTo(2);
        _corpus.Write("src/SampleCorp.Core/Added.cs", "namespace SampleCorp.Core; public class Added { public int Sum(int[] xs) { int s = 0; foreach (int x in xs) { if (x > 0) s += x * 2; } s += xs.Length; return s; } }");
        var after = await _corpus.ScanCoreAsync(app, cached: true);
        await Assert.That(after.UnitsAnalyzed).IsEqualTo(before.UnitsAnalyzed + 1);
    }

    /// <summary>Linked sources lie outside every project folder. At first the file there has nothing to analyze.</summary>
    [Test]
    [Arguments("../Shared/*.cs")]
    [Arguments("$(SharedDir)*.cs")]
    [Arguments("../Shared/*.cs", "../../eng/**/*.props")]
    [Arguments("../Shared/*.cs", "$(DUPLENS_TEST_ENG)Links.props")]
    [Arguments("$([System.IO.Path]::GetFullPath('$(MSBuildProjectDirectory)/../Shared'))/*.cs")] // only MSBuild knows the folder
    public async Task LinkedSources_AreSeen(string pattern, string? import = null)
    {
        const string method = "public int Sum(int[] xs) { int s = 0; foreach (int x in xs) { if (x > 0) s += x * 2; } s += xs.Length; return s; }";
        Directory.CreateDirectory(_corpus.File("src/Shared"));
        _corpus.Edit("src/SampleCorp.App/SampleCorp.App.csproj", "<OutputType>", "<SharedDir>../Shared/</SharedDir><OutputType>");
        string link = $"<ItemGroup><Compile Include=\"{pattern}\" Link=\"Shared/%(Filename).cs\" />";
        if (import is null) _corpus.Edit("src/SampleCorp.App/SampleCorp.App.csproj", "<ItemGroup>", link);
        else
        {
            Directory.CreateDirectory(_corpus.File("eng/deep"));
            string variable = "DUPLENS_TEST_" + Guid.NewGuid().ToString("N"); // tests run in parallel
            Environment.SetEnvironmentVariable(variable, _corpus.File("eng/deep/"));
            import = import.Replace("DUPLENS_TEST_ENG", variable, StringComparison.Ordinal);
            _corpus.Edit("src/SampleCorp.App/SampleCorp.App.csproj", "<ItemGroup>", $"<Import Project=\"{import}\" /><ItemGroup>");
            _corpus.Write("eng/deep/Links.props", $"<Project>{link}</ItemGroup></Project>");
        }
        var app = new ScanOptions(_corpus.File("src/SampleCorp.App/SampleCorp.App.csproj"));
        async Task<int> UnitsAsync()
        {
            var first = await _corpus.ScanCoreAsync(app, cached: true);
            var second = await _corpus.ScanCoreAsync(app, cached: true);
            await Assert.That(second.FromCache).IsEqualTo(!pattern.Contains("::", StringComparison.Ordinal))
                .Because(string.Join("; ", first.LoadDiagnostics.Concat(second.LoadDiagnostics).Concat(second.LoadIssues?.Select(i => i.Message) ?? [])));
            return second.UnitsAnalyzed;
        }
        int before = await UnitsAsync();
        _corpus.Write("src/Shared/First.cs", "namespace Shared; public class First;");
        await Assert.That(await UnitsAsync()).IsEqualTo(before);
        _corpus.Write("src/Shared/First.cs", $"namespace Shared; public class First {{ {method} }}");
        await Assert.That(await UnitsAsync()).IsEqualTo(before + 1);
        _corpus.Write("src/Shared/Second.cs", $"namespace Shared; public class Second {{ {method} }}");
        await Assert.That(await UnitsAsync()).IsEqualTo(before + 2);
        File.Delete(_corpus.File("src/Shared/First.cs"));
        await Assert.That(await UnitsAsync()).IsEqualTo(before + 1);
    }

    /// <summary>No file changes, only the environment that a condition of the project reads.</summary>
    [Test]
    [Arguments("<Import Project=\"../../eng/Links.props\" Condition=\"'$(VAR)' == 'yes'\" />")]
    [Arguments("<PropertyGroup><DefineConstants Condition=\"'$(VAR)' == 'yes'\">$(DefineConstants);EXTRA</DefineConstants></PropertyGroup>")]
    public async Task EnvironmentOfConditions_IsSeen(string content)
    {
        string variable = "DUPLENS_TEST_" + Guid.NewGuid().ToString("N"); // tests run in parallel
        const string method = "{ public static int Sum(int[] v) { int s = 0; foreach (int x in v) { if (x > 3) s += x * 2; else s -= x; } return s; } }";
        _corpus.Edit("src/SampleCorp.App/SampleCorp.App.csproj", "<ItemGroup>", content.Replace("VAR", variable, StringComparison.Ordinal) + "<ItemGroup>");
        Directory.CreateDirectory(_corpus.File("eng"));
        Directory.CreateDirectory(_corpus.File("src/Shared"));
        _corpus.Write("eng/Links.props", "<Project><ItemGroup><Compile Include=\"../Shared/*.cs\" /></ItemGroup></Project>");
        _corpus.Write("src/Shared/Linked.cs", $"namespace SampleCorp.App; public static class Linked {method}");
        _corpus.Write("src/SampleCorp.App/Extra.cs", $"#if EXTRA\nnamespace SampleCorp.App; public static class Extra {method}\n#endif");
        var options = new ScanOptions(_corpus.Solution);

        Environment.SetEnvironmentVariable(variable, "no");
        var first = await _corpus.ScanCoreAsync(options, cached: true);
        Environment.SetEnvironmentVariable(variable, "yes");
        var second = await _corpus.ScanCoreAsync(options, cached: true);
        await Assert.That(second.UnitsAnalyzed).IsEqualTo(first.UnitsAnalyzed + 1);
        await Assert.That((await _corpus.ScanCoreAsync(options, cached: true)).FromCache).IsTrue();
    }

    /// <summary>The first scans run without a package or an assembly. Bringing it changes no source and no project.</summary>
    [Test]
    [Arguments(true)]
    [Arguments(false)]
    public async Task RepairedLoad_IsSeen(bool package)
    {
        _corpus.Edit("src/SampleCorp.App/SampleCorp.App.csproj", "<ItemGroup>", package
            ? "<ItemGroup><PackageReference Include=\"Dapper\" Version=\"DAPPER\" />".Replace("DAPPER", DapperVersion(), StringComparison.Ordinal)
            : "<ItemGroup><Reference Include=\"Dapper\"><HintPath>..\\..\\lib\\Dapper.dll</HintPath></Reference>");
        _corpus.Write("src/SampleCorp.App/Client.cs", "using Dapper; namespace SampleCorp.App; public class Client { public DynamicParameters? P; }");
        var options = new ScanOptions(_corpus.Solution);
        ScanResult broken;
        int scans = 0;
        do broken = await _corpus.ScanCoreAsync(options, cached: true); while (!broken.FromCache && ++scans < 4);
        await Assert.That(broken.FromCache).IsTrue();
        await Assert.That(broken.LoadIssues!.Any(i => i.Kind == LoadIssueKind.UnresolvedReferences)).IsTrue();
        await Assert.That(Describe(broken)).IsEqualTo(Describe(await _corpus.ScanCoreAsync(options, cached: false)));

        if (package) await _corpus.RestoreAsync();
        else
        {
            Directory.CreateDirectory(_corpus.File("lib"));
            File.Copy(typeof(Dapper.SqlMapper).Assembly.Location, _corpus.File("lib/Dapper.dll"));
        }
        var repaired = await _corpus.ScanCoreAsync(options, cached: true);
        await Assert.That(repaired.LoadIssues!).IsEmpty();
        await Assert.That(repaired.FromCache).IsFalse();
        await Assert.That((await _corpus.ScanCoreAsync(options, cached: true)).FromCache).IsTrue();

        // And back again: a restore for other projects, a cleaned folder.
        File.Delete(package ? _corpus.File("src/SampleCorp.App/obj/project.assets.json") : _corpus.File("lib/Dapper.dll"));
        var lost = await _corpus.ScanCoreAsync(options, cached: true);
        await Assert.That(lost.LoadIssues!.Any(i => i.Kind == LoadIssueKind.UnresolvedReferences)).IsTrue();
        await Assert.That(Describe(lost)).IsEqualTo(Describe(await _corpus.ScanCoreAsync(options, cached: false)));
    }

    /// <summary>The path of the library stays, so its text alone tells that the calls mean something else now.</summary>
    [Test]
    [Arguments("lib")]
    [Arguments("src/SampleCorp.App/obj/ref")] // the folder of build results, but not a result of these projects
    public async Task ReplacedAssembly_IsSeen(string folder)
    {
        Directory.CreateDirectory(_corpus.File(folder));
        void Build(string type)
        {
            var compilation = Microsoft.CodeAnalysis.CSharp.CSharpCompilation.Create("Tool",
                [Microsoft.CodeAnalysis.CSharp.CSharpSyntaxTree.ParseText($"public static class Tool {{ public static {type} Get() => 1; }}")],
                [Microsoft.CodeAnalysis.MetadataReference.CreateFromFile(typeof(object).Assembly.Location)],
                new Microsoft.CodeAnalysis.CSharp.CSharpCompilationOptions(Microsoft.CodeAnalysis.OutputKind.DynamicallyLinkedLibrary));
            using (var file = File.Create(_corpus.File(folder + "/Tool.dll")))
                if (!compilation.Emit(file).Success) throw new InvalidOperationException("Tool.dll was not built");
        }
        Build("int");
        _corpus.Edit("src/SampleCorp.App/SampleCorp.App.csproj", "<ItemGroup>", "<ItemGroup><Reference Include=\"Tool\"><HintPath>../../FOLDER/Tool.dll</HintPath></Reference>".Replace("FOLDER", folder, StringComparison.Ordinal));
        _corpus.Write("src/SampleCorp.App/Client.cs", """
            namespace SampleCorp.App;
            public static class Client
            {
                private static int Show(int x) => x + 1;
                private static int Show(long x) => 2;
                public static int Use(int[] values)
                {
                    int sum = Show(Tool.Get());
                    foreach (int value in values) if (value > 3) sum += value * 2;
                    return sum;
                }
            }
            """);
        string Client(UnitBatch batch) => Describe(batch.Units.Single(u => u.Info.SymbolKey.Contains(".Client.Use(", StringComparison.Ordinal)));
        string before = Client(await ExtractAsync(cached: true));
        await Assert.That((await ExtractAsync(cached: true)).FromCache).IsTrue();
        Build("long");
        string after = Client(await ExtractAsync(cached: true));
        await Assert.That(after).IsNotEqualTo(before);
        await Assert.That(after).IsEqualTo(Client(await ExtractAsync(cached: false)));

        await Assert.That((await ExtractAsync(cached: true)).FromCache).IsTrue();
        File.Delete(_corpus.File(folder + "/Tool.dll"));
        var lost = await ExtractAsync(cached: true);
        await Assert.That(lost.FromCache).IsFalse();
        await Assert.That(Client(lost)).IsNotEqualTo(after);
        await Assert.That(Client(lost)).IsEqualTo(Client(await ExtractAsync(cached: false)));
    }

    /// <summary>This loader restores packages itself, and its own files must not pass for a change during the scan.</summary>
    [Test]
    public async Task ResultOfBuildalyzer_IsServedFromTheCache()
    {
        var options = new ScanOptions(_corpus.Solution, Loader: LoaderKind.Buildalyzer);
        var first = await _corpus.ScanCoreAsync(options, cached: true);
        await Assert.That(first.LoaderUsed).IsEqualTo("buildalyzer");
        var second = await _corpus.ScanCoreAsync(options, cached: true);
        await Assert.That(second.FromCache).IsTrue().Because(string.Join("; ", first.LoadDiagnostics));
        await Assert.That(Describe(second)).IsEqualTo(Describe(first));
    }

    /// <summary>The one this repository is built with, so that it is already downloaded.</summary>
    private static string DapperVersion() => System.Diagnostics.FileVersionInfo.GetVersionInfo(typeof(Dapper.SqlMapper).Assembly.Location).ProductVersion!.Split('+')[0];

    /// <summary>Unchanged projects are taken from their records, so a wrong record would spoil every later scan.</summary>
    [Test]
    [Arguments("UPDATE projects SET files_analyzed = 100")]
    [Arguments("UPDATE projects SET units = x'00'")]
    [Arguments("UPDATE projects SET is_test = 'yes'")]
    [Arguments("DELETE FROM projects WHERE name = 'SampleCorp.Core'")]
    public async Task DamagedProjectRecord_IsReplaced(string damage)
    {
        var options = new ScanOptions(_corpus.Solution);
        await _corpus.ScanCoreAsync(options, cached: true);
        await using (var db = new Microsoft.Data.Sqlite.SqliteConnection($"Data Source={_corpus.Index}"))
        {
            await db.OpenAsync();
            await using var command = db.CreateCommand();
            command.CommandText = damage;
            await Assert.That(await command.ExecuteNonQueryAsync()).IsGreaterThan(0);
        }
        _corpus.Write("src/SampleCorp.App/Added.cs", "namespace SampleCorp.App; public class Added;");
        var expected = await _corpus.ScanCoreAsync(options, cached: false);
        for (int run = 0; run < 2; run++)
        {
            var scanned = await _corpus.ScanCoreAsync(options, cached: true);
            await Assert.That(scanned.LoaderUsed).IsEqualTo("msbuild-incremental");
            await Assert.That(Describe(scanned)).IsEqualTo(Describe(expected));
            bool noticed = scanned.LoadDiagnostics.Any(d => d.Contains("cache is damaged", StringComparison.Ordinal));
            await Assert.That(noticed).IsEqualTo(run == 0);
        }
    }

    /// <summary>Two solutions of one folder share the default index.</summary>
    [Test]
    public async Task AnotherSolutionOfTheFolder_IsNotServedFromTheCache()
    {
        _corpus.Write("Part.slnx", "<Solution><Project Path=\"src/SampleCorp.Core/SampleCorp.Core.csproj\" /></Solution>");
        var whole = new ScanOptions(_corpus.Solution);
        var part = new ScanOptions(_corpus.File("Part.slnx"));
        await Assert.That((await _corpus.ScanCoreAsync(whole, cached: true)).ProjectsAnalyzed).IsEqualTo(2);
        var scanned = await _corpus.ScanCoreAsync(part, cached: true);
        await Assert.That(scanned.LoaderUsed).IsEqualTo("msbuild-incremental");
        await Assert.That(scanned.ProjectsAnalyzed).IsEqualTo(1);
        await Assert.That(scanned.UnitsAnalyzed).IsGreaterThan(0);
        await Assert.That(Describe(scanned)).IsEqualTo(Describe(await _corpus.ScanCoreAsync(part, cached: false)));
    }

    /// <summary>Edits the library and compares the method that uses it, whose own project stays untouched. Equal results
    /// alone would prove nothing: two empty scans are equal, and so are two full ones after a silent fallback.</summary>
    private async Task AssertEditReachesClientAsync(string before, string after)
    {
        var original = await ExtractAsync(cached: true);
        await Assert.That(original.LoaderUsed).IsEqualTo("msbuild-incremental");
        string client = Client(original);
        _corpus.Edit("src/SampleCorp.Core/Library.cs", before, after);

        var incremental = await ExtractAsync(cached: true);
        await Assert.That(incremental.LoaderUsed).IsEqualTo("msbuild-incremental");
        await Assert.That(Client(incremental)).IsNotEqualTo(client);
        var full = await ExtractAsync(cached: false);
        await Assert.That(full.LoaderUsed).IsEqualTo("msbuild");
        await Assert.That(Units(incremental)).IsEqualTo(Units(full));

        static string Client(UnitBatch batch) => Describe(batch.Units.Single(u => u.Info.SymbolKey.Contains(".Client.Use(", StringComparison.Ordinal)));
        static string Units(UnitBatch batch) => string.Join('\n', batch.Units.Select(Describe).Order(StringComparer.Ordinal));
    }

    private Task<UnitBatch> ExtractAsync(bool cached) => Task.Run(async () =>
    {
        if (cached) await CorpusCopy.SettleAsync();
        using var cache = cached ? new Storage.SqliteUnitCache(_corpus.Index) : null;
        using var roslyn = new Roslyn.RoslynUnitSource();
        IUnitSource source = cache is null ? roslyn : new Storage.CachedUnitSource(roslyn, cache, Roslyn.ShapeNormalizer.Version);
        return await source.ExtractAsync(new ScanOptions(_corpus.Solution), CancellationToken.None);
    });

    private static string Describe(ExtractedUnit u) => $"{u.Info.SymbolKey} {u.ContentSig.ToHex()} {u.BehaviorSig.ToHex()} " +
        $"{string.Join(',', u.ApiSet)} {string.Join(',', u.Refs.Select(r => r.CalleeDocId))} {string.Join(';', u.Behavior)}";

    /// <summary>In the order of the report: the sides of a pair decide how the difference between them is worded.</summary>
    private static string Describe(ScanResult r) => string.Join('\n',
        r.Families.Select(f => $"{f.Kind} {f.FamilyFingerprint.ToHex()} {f.Priority} {f.Review} {f.Advice?.Action} {f.RefactorLocation} {f.Hint} " +
            $"{string.Join(", ", f.Members.Select(m => m.Info.SymbolKey))} {string.Join(", ", f.Edges?.Select(e => $"{e.A} {e.B} {e.Kind}") ?? [])}")
            .Prepend($"units {r.UnitsAnalyzed}, files {r.FilesAnalyzed}, projects {r.ProjectsAnalyzed}, issues {r.LoadIssues?.Count ?? 0}"));

    public void Dispose() => _corpus.Dispose();
}
