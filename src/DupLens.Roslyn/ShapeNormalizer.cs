using System.Collections.Immutable;
using System.IO.Hashing;
using DupLens.Core;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace DupLens.Roslyn;

public sealed record NormalizedShape(
    SyntaxNode Node,
    int TokenCount,
    int StatementCount,
    Hash128 RawTokenHash,
    Hash128 ShapeHash,
    Hash128 ShapeHashP,
    ImmutableArray<NormToken> Tokens,
    ImmutableArray<Hash128> SubtreeBag);

/// <summary>
/// Syntactic shape normalization (rules unchanged since M0):
///  - trivia stripped (hasher ignores it anyway);
///  - locals/parameters alpha-renamed to positional slots ($p0.., $v0..) — symbols used only to
///    CLASSIFY identifiers, no cross-file type info enters the shape (keeps the file-level cache valid);
///  - method/constructor NAMES placeholdered ($method/$ctor) — renamed clones usually differ in name;
///    recursive self-references → $self;
///  - expression bodies → blocks;
///  - literals kept for ShapeHash, placeholdered for ShapeHashP;
///  - `var` stays `var` (deliberate: shape must not depend on referenced assemblies; the difference
///    is absorbed by the content layer + T3 verification in M1);
///  - no statement reordering, no for↔foreach unification.
/// M1 adds verification features derived from the same rewritten tree: the normalized token stream
/// (parametric literals, with relative line offsets) and the subtree bag (size ≥ q).
/// Bump Version whenever normalization rules, derived features, or extraction filters change —
/// it is part of the cache key, so stale cached units are invalidated.
/// </summary>
public static class ShapeNormalizer
{
    public const string Version = "m3.11";

    public static NormalizedShape Normalize(SyntaxNode unitNode, SemanticModel model, SymbolBindingCache? cache = null)
    {
        cache ??= new SymbolBindingCache(model);
        var slots = SlotMap.Build(unitNode, cache);
        var rootSymbol = cache.GetDeclaredSymbol(unitNode) as IMethodSymbol;
        var rewriter = new ShapeRewriter(cache, slots, rootSymbol);
        var rewritten = rewriter.Visit(unitNode)!;

        // One walk over the rewritten tree collects the real token stream and the non-block statement count
        // (replaces separate DescendantTokens + DescendantNodes enumerations).
        var normTokens = new List<SyntaxToken>();
        int stmtCount = 0;
        foreach (var child in rewritten.ChildNodesAndTokens())
            WalkRewritten(child, normTokens, ref stmtCount);

        var bagMap = new Dictionary<Hash128, int>();
        var (shapeHash, shapeP) = MerkleHasher.HashTreeDual(rewritten, bagMap);
        var bag = bagMap.OrderBy(kv => kv.Key.Hi).ThenBy(kv => kv.Key.Lo)
            .SelectMany(kv => Enumerable.Repeat(kv.Key, kv.Value))
            .ToImmutableArray();

        // One walk over the original tokens computes the T1 raw hash and the relative line offsets.
        var (rawTokenHash, tokens) = CollectOriginal(unitNode, normTokens);

        return new NormalizedShape(rewritten, normTokens.Count, stmtCount, rawTokenHash, shapeHash, shapeP, tokens, bag);
    }

    private static void WalkRewritten(SyntaxNodeOrToken n, List<SyntaxToken> tokens, ref int stmtCount)
    {
        if (n.IsToken)
        {
            var t = n.AsToken();
            if (IsRealToken(t)) tokens.Add(t);
            return;
        }
        var node = n.AsNode()!;
        if (node is StatementSyntax and not BlockSyntax) stmtCount++;
        foreach (var child in node.ChildNodesAndTokens())
            WalkRewritten(child, tokens, ref stmtCount);
    }

    /// <summary>T1 raw token hash + normalized token stream with relative line offsets, from a single
    /// forward walk of the ORIGINAL tokens. The rewritten tree is detached, so lines come from the
    /// original tokens: index-aligned when the rewriter preserved the token count (block bodies),
    /// proportionally mapped otherwise (blockified expression bodies). A monotone pointer over the
    /// line collection replaces a GetLineSpan binary search per token (tokens are in source order).</summary>
    private static (Hash128 RawHash, ImmutableArray<NormToken> Tokens) CollectOriginal(
        SyntaxNode unitNode, List<SyntaxToken> normTokens)
    {
        var tree = unitNode.SyntaxTree!;
        var lines = tree.GetText().Lines;
        int unitStartLine = lines.GetLinePosition(unitNode.SpanStart).Line;

        var raw = new XxHash128();
        var origLines = new List<int>();
        int li = 0;
        foreach (var t in unitNode.DescendantTokens())
        {
            if (!IsRealToken(t)) continue;
            MerkleHasher.AppendString(raw, t.ValueText);
            int pos = t.SpanStart;
            while (li < lines.Count - 1 && lines[li].EndIncludingLineBreak <= pos) li++;
            origLines.Add(li - unitStartLine);
        }
        var rawHash = Hash128.FromBytes(raw.GetHashAndReset());

        int origCount = origLines.Count;
        var tokens = ImmutableArray.CreateRange(normTokens.Select((t, i) =>
        {
            int oi = origCount == 0 ? 0
                : normTokens.Count == origCount ? i
                : (int)((long)i * origCount / normTokens.Count);
            int line = origCount == 0 ? 0 : origLines[Math.Min(oi, origCount - 1)];
            return new NormToken((ushort)t.RawKind, MerkleHasher.CanonicalTokenText(t, parametric: true), line);
        }));
        return (rawHash, tokens);
    }

    private static bool IsRealToken(SyntaxToken t) =>
        !t.IsKind(SyntaxKind.None) && !t.IsKind(SyntaxKind.EndOfFileToken);
}

/// <summary>Deterministic positional slots: parameters $p*, locals/local-functions $v*, declaration order first.</summary>
internal sealed class SlotMap
{
    private readonly Dictionary<ISymbol, string> _map = new(SymbolEqualityComparer.Default);
    private int _p, _v;

    public static SlotMap Build(SyntaxNode unit, SymbolBindingCache cache)
    {
        var m = new SlotMap();
        foreach (var d in unit.DescendantNodes())
        {
            ISymbol? sym = d switch
            {
                ParameterSyntax p => cache.GetDeclaredSymbol(p),
                VariableDeclaratorSyntax v => cache.GetDeclaredSymbol(v),
                SingleVariableDesignationSyntax s => cache.GetDeclaredSymbol(s),
                ForEachStatementSyntax f => cache.GetDeclaredSymbol(f),
                CatchDeclarationSyntax c => cache.GetDeclaredSymbol(c),
                LocalFunctionStatementSyntax lf => cache.GetDeclaredSymbol(lf),
                _ => null,
            };
            if (sym is not null) m.GetOrAdd(sym);
        }
        return m;
    }

    public string GetOrAdd(ISymbol sym)
    {
        if (_map.TryGetValue(sym, out var s)) return s;
        s = sym is IParameterSymbol ? $"$p{_p++}" : $"$v{_v++}";
        _map[sym] = s;
        return s;
    }

    public bool TryGet(ISymbol sym, out string slot) => _map.TryGetValue(sym, out slot!);
}

internal sealed class ShapeRewriter(SymbolBindingCache cache, SlotMap slots, IMethodSymbol? rootSymbol) : CSharpSyntaxRewriter
{
    public override SyntaxToken VisitToken(SyntaxToken token) => token.WithoutTrivia();

    public override SyntaxNode? VisitIdentifierName(IdentifierNameSyntax node)
    {
        // node is from the ORIGINAL tree (rewriter visits originals) → SemanticModel is valid here.
        var sym = cache.GetSymbolInfo(node).Symbol;

        if (sym is IMethodSymbol ms && rootSymbol is not null &&
            SymbolEqualityComparer.Default.Equals(ms.OriginalDefinition, rootSymbol.OriginalDefinition))
            return SyntaxFactory.IdentifierName("$self");

        if (IsRenamable(sym))
            return SyntaxFactory.IdentifierName(slots.GetOrAdd(sym!));

        return base.VisitIdentifierName(node);
    }

    private static bool IsRenamable(ISymbol? sym) =>
        sym is ILocalSymbol or IParameterSymbol
        || sym is IMethodSymbol { MethodKind: MethodKind.LocalFunction };

    public override SyntaxNode? VisitParameter(ParameterSyntax node) =>
        RenameDeclaration(node, base.VisitParameter, n => cache.GetDeclaredSymbol(n), (v, id) => v.WithIdentifier(id));

    public override SyntaxNode? VisitVariableDeclarator(VariableDeclaratorSyntax node) =>
        RenameDeclaration(node, base.VisitVariableDeclarator, n => cache.GetDeclaredSymbol(n), (v, id) => v.WithIdentifier(id));

    public override SyntaxNode? VisitSingleVariableDesignation(SingleVariableDesignationSyntax node) =>
        RenameDeclaration(node, base.VisitSingleVariableDesignation, n => cache.GetDeclaredSymbol(n), (v, id) => v.WithIdentifier(id));

    public override SyntaxNode? VisitForEachStatement(ForEachStatementSyntax node) =>
        RenameDeclaration(node, base.VisitForEachStatement, n => cache.GetDeclaredSymbol(n), (v, id) => v.WithIdentifier(id));

    public override SyntaxNode? VisitCatchDeclaration(CatchDeclarationSyntax node) =>
        RenameDeclaration(node, base.VisitCatchDeclaration, n => cache.GetDeclaredSymbol(n), (v, id) => v.WithIdentifier(id));

    // Visit children first, then rename this declaration's identifier to its alpha-slot (if any).
    // declaredSymbol resolves through the shared binding cache (same symbol as the typed overload).
    private SyntaxNode? RenameDeclaration<T>(
        T node, Func<T, SyntaxNode?> baseVisit, Func<T, ISymbol?> declaredSymbol, Func<T, SyntaxToken, T> withId)
        where T : SyntaxNode
    {
        var v = (T)baseVisit(node)!;
        var sym = declaredSymbol(node);
        return sym is not null && slots.TryGet(sym, out var slot)
            ? withId(v, SyntaxFactory.Identifier(slot)) : v;
    }

    public override SyntaxNode? VisitLocalFunctionStatement(LocalFunctionStatementSyntax node)
    {
        var v = (LocalFunctionStatementSyntax)base.VisitLocalFunctionStatement(node)!;
        var sym = cache.GetDeclaredSymbol(node);
        if (sym is not null && slots.TryGet(sym, out var slot))
            v = v.WithIdentifier(SyntaxFactory.Identifier(slot));
        if (node.ExpressionBody is null) return v;
        bool isVoid = (cache.GetDeclaredSymbol(node) as IMethodSymbol)?.ReturnsVoid ?? false;
        return BlockifyLocalFunction(v, v.ExpressionBody!.Expression, isVoid);
    }

    public override SyntaxNode? VisitMethodDeclaration(MethodDeclarationSyntax node)
    {
        var v = (MethodDeclarationSyntax)base.VisitMethodDeclaration(node)!;
        v = v.WithIdentifier(SyntaxFactory.Identifier("$method"));
        if (node.ExpressionBody is null) return v;
        bool isVoid = (cache.GetDeclaredSymbol(node) as IMethodSymbol)?.ReturnsVoid ?? false;
        StatementSyntax stmt = isVoid
            ? SyntaxFactory.ExpressionStatement(v.ExpressionBody!.Expression)
            : SyntaxFactory.ReturnStatement(v.ExpressionBody!.Expression);
        return v.WithExpressionBody(null)
                .WithSemicolonToken(SyntaxFactory.Token(SyntaxKind.None))
                .WithBody(SyntaxFactory.Block(stmt));
    }

    public override SyntaxNode? VisitConstructorDeclaration(ConstructorDeclarationSyntax node)
    {
        var v = (ConstructorDeclarationSyntax)base.VisitConstructorDeclaration(node)!;
        v = v.WithIdentifier(SyntaxFactory.Identifier("$ctor"));
        if (node.ExpressionBody is null) return v;
        return v.WithExpressionBody(null)
                .WithSemicolonToken(SyntaxFactory.Token(SyntaxKind.None))
                .WithBody(SyntaxFactory.Block(SyntaxFactory.ExpressionStatement(v.ExpressionBody!.Expression)));
    }

    public override SyntaxNode? VisitAccessorDeclaration(AccessorDeclarationSyntax node)
    {
        var v = (AccessorDeclarationSyntax)base.VisitAccessorDeclaration(node)!;
        if (node.ExpressionBody is null) return v;
        StatementSyntax stmt = node.IsKind(SyntaxKind.GetAccessorDeclaration)
            ? SyntaxFactory.ReturnStatement(v.ExpressionBody!.Expression)
            : SyntaxFactory.ExpressionStatement(v.ExpressionBody!.Expression);
        return v.WithExpressionBody(null)
                .WithSemicolonToken(SyntaxFactory.Token(SyntaxKind.None))
                .WithBody(SyntaxFactory.Block(stmt));
    }

    public override SyntaxNode? VisitOperatorDeclaration(OperatorDeclarationSyntax node) =>
        ReturnFromBlock((OperatorDeclarationSyntax)base.VisitOperatorDeclaration(node)!);

    public override SyntaxNode? VisitConversionOperatorDeclaration(ConversionOperatorDeclarationSyntax node) =>
        ReturnFromBlock((ConversionOperatorDeclarationSyntax)base.VisitConversionOperatorDeclaration(node)!);

    private static BaseMethodDeclarationSyntax ReturnFromBlock(BaseMethodDeclarationSyntax v) =>
        v.ExpressionBody is null ? v : v.WithExpressionBody(null)
            .WithSemicolonToken(SyntaxFactory.Token(SyntaxKind.None))
            .WithBody(SyntaxFactory.Block(SyntaxFactory.ReturnStatement(v.ExpressionBody.Expression)));

    private static LocalFunctionStatementSyntax BlockifyLocalFunction(
        LocalFunctionStatementSyntax v, ExpressionSyntax expr, bool isVoid)
    {
        StatementSyntax stmt = isVoid
            ? SyntaxFactory.ExpressionStatement(expr)
            : SyntaxFactory.ReturnStatement(expr);
        return v.WithExpressionBody(null)
                .WithSemicolonToken(SyntaxFactory.Token(SyntaxKind.None))
                .WithBody(SyntaxFactory.Block(stmt));
    }
}
