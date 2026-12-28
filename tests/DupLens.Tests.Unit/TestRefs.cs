using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace DupLens.Tests.Unit;

/// <summary>Shared metadata references (the test host's trusted platform assemblies) for in-memory
/// Roslyn compilations — enough for System.Linq / collections / console to resolve.
/// Shared across all tests: re-creating MetadataReference per compilation re-reads hundreds of
/// assemblies and can OOM the test host; Roslyn caches metadata per reference instance.</summary>
internal static class TestRefs
{
    private static readonly Lazy<List<MetadataReference>> Lazy = new(() =>
        ((string)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES")!)
            .Split(Path.PathSeparator)
            .Where(p => p.EndsWith(".dll", StringComparison.OrdinalIgnoreCase))
            .Select(p => (MetadataReference)MetadataReference.CreateFromFile(p))
            .ToList());

    public static List<MetadataReference> Value => Lazy.Value;
}

/// <summary>Shared in-memory compilation helpers: parse source, build a compilation with TestRefs,
/// and locate a method — used by normalizer/content/canonical/filter tests instead of 4 copies.</summary>
internal static class TestCompilation
{
    public static (SemanticModel Model, MethodDeclarationSyntax Node) Method(string source, string methodName)
    {
        var tree = CSharpSyntaxTree.ParseText(source);
        var comp = CSharpCompilation.Create("Tests", [tree], TestRefs.Value,
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));
        var model = comp.GetSemanticModel(tree);
        var node = tree.GetRoot().DescendantNodes().OfType<MethodDeclarationSyntax>()
            .First(m => m.Identifier.Text == methodName);
        return (model, node);
    }

    public static IMethodSymbol Symbol(string source, string methodName)
    {
        var (model, node) = Method(source, methodName);
        return (IMethodSymbol)model.GetDeclaredSymbol(node)!;
    }
}
