using Microsoft.CodeAnalysis;

namespace DupLens.Roslyn;

/// <summary>Per-tree memoization of semantic binding shared by ShapeNormalizer (rewriter + slot map)
/// and ContentAnalyzer. Both walk the ORIGINAL unit nodes and query the same SemanticModel, so a node
/// bound once is reused across passes and across units in the same tree. Keyed by node reference
/// identity (SyntaxNode does not override equality). Output is identical to direct model calls.</summary>
public sealed class SymbolBindingCache(SemanticModel model)
{
    private readonly Dictionary<SyntaxNode, SymbolInfo> _info = [];
    private readonly Dictionary<SyntaxNode, ISymbol?> _declared = [];

    public SymbolInfo GetSymbolInfo(SyntaxNode node)
    {
        if (_info.TryGetValue(node, out var s)) return s;
        s = model.GetSymbolInfo(node);
        _info[node] = s;
        return s;
    }

    public ISymbol? GetDeclaredSymbol(SyntaxNode node)
    {
        if (_declared.TryGetValue(node, out var s)) return s;
        s = model.GetDeclaredSymbol(node);
        _declared[node] = s;
        return s;
    }
}
