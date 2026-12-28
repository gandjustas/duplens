using DupLens.Core;

namespace DupLens.Tests.Unit;

public class ProjectGraphTests
{
    private static readonly string Root = Path.Combine(Path.GetTempPath(), "sln");
    private static string At(string relative) => Path.Combine(Root, relative);

    private static readonly (string, string)[] Loaded =
    [
        (At("src/Lib/Lib.csproj"), "Lib(net10.0)"),
        (At("src/App/App.csproj"), "App"),
        (At("a/Twin/Twin.csproj"), "Twin-A"),
        (At("b/Twin/Twin.csproj"), "Twin-B"),
    ];

    [Test]
    [Arguments(@"..\Lib\Lib.csproj", "Lib(net10.0)")]
    [Arguments("../Lib/Lib.csproj", "Lib(net10.0)")]
    [Arguments("$(SolutionDir)src/Lib/Lib.csproj", "Lib(net10.0)")]
    [Arguments("../../b/Twin/Twin.csproj", "Twin-B")]
    [Arguments("$(Dir)/Twin/Twin.csproj", "Twin")]
    [Arguments("../Outside/Outside.csproj", "Outside")]
    public async Task ResolveReferences_UsesLoadedProjectName(string include, string expected) =>
        await Assert.That(ProjectGraph.ResolveReferences(At("src/App/App.csproj"), [include], Loaded).Single()).IsEqualTo(expected);

    private static Dictionary<string, IReadOnlyList<string>> Graph(string text) => text.Split(';', StringSplitOptions.RemoveEmptyEntries)
        .Select(p => p.Split(':')).ToDictionary(p => p[0].Trim(), p => (IReadOnlyList<string>)p[1].Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries), StringComparer.OrdinalIgnoreCase);

    /// <summary>MSBuild lists App → Core only because Mid depends on Core. References it does not know, for example
    /// under a false condition, are not dependencies; the ones it knows from an imported file are.</summary>
    [Test]
    [Arguments("App:Mid,Core; Mid:Core; Core:", "App:Mid; Mid:Core", "Mid")]
    [Arguments("App:Mid,Core; Mid:Core; Core:", "App:Mid,Core; Mid:Core", "Mid,Core")]
    [Arguments("App:Mid; Mid:; Core:", "App:Mid,Core", "Mid")]
    [Arguments("App:Mid,Core; Mid:; Core:", "App:Mid", "Mid,Core")]
    [Arguments("App:Mid; Mid:App", "App:Mid; Mid:App", "Mid")]
    public async Task Direct_KeepsWhatMsBuildKnowsAndTheProjectDeclares(string evaluated, string declared, string expected) =>
        await Assert.That(string.Join(',', ProjectGraph.Direct(Graph(evaluated), Graph(declared))["App"])).IsEqualTo(expected);

    [Test]
    public async Task Closure_FollowsReferencesOfReferences()
    {
        var graph = Graph("App:Mid; Mid:Core,App; Core:Outside");
        await Assert.That(string.Join(',', ProjectGraph.Closure("App", graph))).IsEqualTo("Core,Mid,Outside");
        await Assert.That(ProjectGraph.Closure("Unknown", graph)).IsEmpty();
    }

    [Test]
    public async Task ReachableFromProduction_SkipsOnlyUnreferencedTestProjects()
    {
        (string, bool, IReadOnlyList<string>)[] projects =
        [
            ("App", false, ["Shared.Testing"]), ("Shared.Testing", true, []), ("App.Tests", true, ["App"]),
        ];
        var reachable = ProjectGraph.ReachableFromProduction(projects);
        await Assert.That(reachable.Order(StringComparer.Ordinal).SequenceEqual(["App", "Shared.Testing"])).IsTrue();
    }
}
