using System.Text.RegularExpressions;
using Microsoft.CodeAnalysis;

namespace DupLens.Roslyn;

/// <summary>Unit/project filtering predicates shared by the extractor and the loader.</summary>
public static class UnitFilters
{
    /// <summary>[GeneratedCode]/[CompilerGenerated] on the symbol or any containing type.</summary>
    public static bool IsGeneratedCode(ISymbol symbol)
    {
        for (ISymbol? s = symbol; s is not null; s = s.ContainingType)
        {
            if (s.GetAttributes().Any(a => a.AttributeClass?.ToDisplayString() is
                    "System.CodeDom.Compiler.GeneratedCodeAttribute"
                    or "System.Runtime.CompilerServices.CompilerGeneratedAttribute"))
                return true;
            if (s is INamedTypeSymbol) break;
        }
        return false;
    }

    /// <summary>EF Core migration / model-snapshot scaffold. Their Up/Down/BuildModel bodies are
    /// generated but carry no [GeneratedCode]; the class is marked [Migration]/[DbContext] or derives
    /// from Migration/ModelSnapshot. Matching by attribute/base name keeps this independent of whether
    /// the EF assembly is referenced.</summary>
    public static bool IsEfScaffold(INamedTypeSymbol? type)
    {
        for (var t = type; t is not null; t = t.BaseType)
        {
            if (t.GetAttributes().Any(a => a.AttributeClass?.Name is "MigrationAttribute" or "DbContextAttribute"))
                return true;
            var b = t.BaseType;
            if (b is not null && b.Name is "Migration" or "ModelSnapshot" &&
                b.ContainingNamespace.ToDisplayString().StartsWith("Microsoft.EntityFrameworkCore", StringComparison.Ordinal))
                return true;
        }
        return false;
    }

    /// <summary>A test project by name, or by reference to a test framework.</summary>
    public static bool IsTestProject(string name, Compilation compilation) =>
        IsTestProjectName(name) || compilation.ReferencedAssemblyNames.Any(r =>
            r.Name.StartsWith("TUnit.", StringComparison.OrdinalIgnoreCase) ||
            r.Name.Contains("xunit", StringComparison.OrdinalIgnoreCase) ||
            r.Name.Contains("nunit", StringComparison.OrdinalIgnoreCase) ||
            r.Name.Contains("MSTest", StringComparison.OrdinalIgnoreCase) ||
            r.Name.Contains("TestPlatform", StringComparison.OrdinalIgnoreCase));

    /// <summary>Test-project naming: *.Tests / *.Test / *.UnitTests / *.IntegrationTests / *.E2ETests /
    /// *.Testing as a whole dot-separated segment (so "Contest" or "Latest" do not match).
    /// Multi-target project names carry a TFM suffix ("Foo.Tests(net11.0)") — strip it before matching.</summary>
    public static bool IsTestProjectName(string name)
    {
        int paren = name.IndexOf('(');
        if (paren > 0) name = name[..paren];
        return Regex.IsMatch(name, @"(^|\.)(Tests?|UnitTests?|IntegrationTests?|E2ETests?|Testing)(\.|$)", RegexOptions.IgnoreCase | RegexOptions.ExplicitCapture | RegexOptions.NonBacktracking);
    }
}
