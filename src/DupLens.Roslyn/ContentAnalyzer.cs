using System.Collections.Immutable;
using DupLens.Core;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using System.IO.Hashing;

namespace DupLens.Roslyn;

/// <summary>
/// Semantic content layer (§5.2): ContentSig = hash of the ordered sequence of resolved
/// symbols/types (OriginalDefinition, fully qualified). Literal VALUES never enter the signature,
/// so T2p literal variants keep equal ContentSig; literal TYPES and `var` vs explicit types resolve
/// to the same canonical types. ApiSet = distinct resolved callees + used types (ApiJaccard,
/// shape-only filter). Refs = outgoing graph edges (§6) for fan-in / candidate expansion / LCA.
/// Unresolved (error) symbols are skipped.
/// </summary>
public static class ContentAnalyzer
{
    private static readonly SymbolDisplayFormat Fmt = new(
        globalNamespaceStyle: SymbolDisplayGlobalNamespaceStyle.Included,
        typeQualificationStyle: SymbolDisplayTypeQualificationStyle.NameAndContainingTypesAndNamespaces,
        genericsOptions: SymbolDisplayGenericsOptions.IncludeTypeParameters,
        memberOptions: SymbolDisplayMemberOptions.IncludeParameters
                     | SymbolDisplayMemberOptions.IncludeContainingType,
        parameterOptions: SymbolDisplayParameterOptions.IncludeType
                        | SymbolDisplayParameterOptions.IncludeParamsRefOut,
        miscellaneousOptions: SymbolDisplayMiscellaneousOptions.UseSpecialTypes
                            | SymbolDisplayMiscellaneousOptions.EscapeKeywordIdentifiers);

    public static (Hash128 ContentSig, ImmutableArray<string> ApiSet, ImmutableArray<SymbolRef> Refs) Analyze(
        SyntaxNode unitNode, SemanticModel model, SymbolBindingCache? cache = null)
    {
        cache ??= new SymbolBindingCache(model);
        var seq = new List<string>();
        var api = new HashSet<string>(StringComparer.Ordinal);
        var refs = new HashSet<SymbolRef>();
        // A type/callee used N times is formatted once (ToDisplayString is comparatively costly).
        var display = new Dictionary<ISymbol, string>(SymbolEqualityComparer.Default);
        string Display(ISymbol sym) =>
            display.TryGetValue(sym, out var s) ? s : display[sym] = sym.ToDisplayString(Fmt);

        void AddRef(ISymbol? sym, EdgeKind kind)
        {
            if (sym is null or IErrorTypeSymbol) return;
            string? id = DocumentationCommentId.CreateDeclarationId(sym.OriginalDefinition);
            if (id is not null) refs.Add(new SymbolRef(id, kind));
        }

        void AddType(ITypeSymbol? type)
        {
            if (type is null or IErrorTypeSymbol) return;
            string s = "type:" + Display(type);
            seq.Add(s);
            api.Add(s);
            AddRef(type, EdgeKind.UsesType);
        }

        void AddApi(string prefix, ISymbol? symbol, EdgeKind kind)
        {
            if (symbol is null || symbol is IErrorTypeSymbol) return;
            string s = prefix + Display(symbol.OriginalDefinition);
            seq.Add(s);
            api.Add(s);
            AddRef(symbol, kind);
        }

        if (cache.GetDeclaredSymbol(unitNode) is IMethodSymbol root)
        {
            AddType(root.ReturnType);
            foreach (var p in root.Parameters) AddType(p.Type);
            // overrides edge → fan-in flows to base/interface definitions (virtual dispatch, §6)
            for (var o = root.OverriddenMethod; o is not null; o = o.OverriddenMethod)
                AddRef(o, EdgeKind.Overrides);
        }

        foreach (var node in unitNode.DescendantNodes())
        {
            switch (node)
            {
                case InvocationExpressionSyntax inv:
                    AddApi("call:", cache.GetSymbolInfo(inv).Symbol as IMethodSymbol, EdgeKind.Calls);
                    break;
                case ObjectCreationExpressionSyntax oc:
                    if (cache.GetSymbolInfo(oc).Symbol is IMethodSymbol ctor) AddApi("new:", ctor, EdgeKind.Calls);
                    else AddType(cache.GetSymbolInfo(oc.Type).Symbol as ITypeSymbol);
                    break;
                case MemberAccessExpressionSyntax ma:
                    var sym = cache.GetSymbolInfo(ma).Symbol;
                    if (sym is IMethodSymbol) AddApi("member:", sym, EdgeKind.Calls);
                    else if (sym is IPropertySymbol or IFieldSymbol) AddApi("member:", sym, EdgeKind.UsesType);
                    break;
                case VariableDeclaratorSyntax vd:
                    AddType((cache.GetDeclaredSymbol(vd) as ILocalSymbol)?.Type);
                    break;
                case IdentifierNameSyntax or GenericNameSyntax or QualifiedNameSyntax
                     or AliasQualifiedNameSyntax or PredefinedTypeSyntax:
                    AddType(cache.GetSymbolInfo(node).Symbol as INamedTypeSymbol);
                    break;
            }
        }

        var h = new XxHash128();
        foreach (var s in seq)
            MerkleHasher.AppendString(h, s);
        return (Hash128.FromBytes(h.GetHashAndReset()),
            api.OrderBy(x => x, StringComparer.Ordinal).ToImmutableArray(),
            refs.ToImmutableArray());
    }
}
