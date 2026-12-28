using System.Collections.Immutable;
using System.IO.Hashing;
using System.Text;
using DupLens.Core;
using Microsoft.CodeAnalysis;

namespace DupLens.Roslyn;

/// <summary>Canonical rendering for embeddings (§7): signature with resolved types + normalized body
/// (parametric literals, alpha-renamed locals) + resolved callees/types. Stable for semantically
/// equivalent methods; literal values and local names do not affect it. Computed only when --semantic.</summary>
public static class CanonicalRenderer
{
    private static readonly SymbolDisplayFormat Fmt = SymbolDisplayFormat.FullyQualifiedFormat
        .WithMiscellaneousOptions(SymbolDisplayMiscellaneousOptions.UseSpecialTypes | SymbolDisplayMiscellaneousOptions.EscapeKeywordIdentifiers);

    public static (string Text, Hash128 Hash) Render(
        IMethodSymbol symbol, ImmutableArray<NormToken> tokens, ImmutableArray<string> apiSet)
    {
        var sb = new StringBuilder();
        // Method name is intentionally excluded (renamed clones must share canonical text); signature
        // is resolved return/param types only.
        sb.Append(symbol.ReturnType.ToDisplayString(Fmt)).Append(" method(");
        sb.Append(string.Join(", ", symbol.Parameters.Select(p => p.Type.ToDisplayString(Fmt))));
        sb.Append(")\n");
        if (!tokens.IsDefaultOrEmpty)
            sb.Append(string.Join(" ", tokens.Select(t => t.Text))).Append('\n');
        if (!apiSet.IsDefaultOrEmpty)
            sb.Append(string.Join(", ", apiSet));

        string text = sb.ToString();
        var h = new XxHash128();
        h.Append(Encoding.UTF8.GetBytes(text));
        return (text, Hash128.FromBytes(h.GetHashAndReset()));
    }
}
