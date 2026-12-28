using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace DupLens.History;

/// <summary>A method as plain text. Nothing here comes from DupLens, so the pairs are found independently of it.</summary>
internal sealed record MethodText(string File, string Key, string Name, int Line, int Tokens,
    HashSet<string> Trigrams, HashSet<string> Calls, string Text)
{
    public string Id => File + "|" + Key;

    public static MethodText[] Parse(string file, string source)
    {
        var found = new List<MethodText>();
        foreach (var method in CSharpSyntaxTree.ParseText(source).GetRoot().DescendantNodes().OfType<BaseMethodDeclarationSyntax>())
        {
            CSharpSyntaxNode? body = (CSharpSyntaxNode?)method.Body ?? method.ExpressionBody;
            if (body is null) continue;
            string name = method switch
            {
                MethodDeclarationSyntax m => m.Identifier.Text,
                ConstructorDeclarationSyntax => ".ctor",
                _ => method.Kind().ToString(),
            };
            var tokens = body.DescendantTokens().Select(t => t.IsKind(SyntaxKind.StringLiteralToken) ? "\"\"" : t.Text).ToArray();
            var trigrams = new HashSet<string>(StringComparer.Ordinal);
            for (int i = 0; i + 3 <= tokens.Length; i++) trigrams.Add(string.Join(' ', tokens[i], tokens[i + 1], tokens[i + 2]));
            var calls = body.DescendantNodes().OfType<InvocationExpressionSyntax>().Select(i => i.Expression switch
            {
                MemberAccessExpressionSyntax x => x.Name.Identifier.Text,
                MemberBindingExpressionSyntax x => x.Name.Identifier.Text,
                SimpleNameSyntax x => x.Identifier.Text,
                _ => "",
            }).Where(c => c.Length > 0).ToHashSet(StringComparer.Ordinal);
            string type = string.Join('.', method.Ancestors().OfType<BaseTypeDeclarationSyntax>().Reverse().Select(t => t.Identifier.Text));
            string parameters = string.Join(',', method.ParameterList.Parameters.Select(p => p.Type?.ToString()));
            found.Add(new MethodText(file, $"{type}.{name}({parameters})", name,
                method.GetLocation().GetLineSpan().StartLinePosition.Line + 1, tokens.Length, trigrams, calls, method.ToString()));
        }
        return [.. found];
    }

    /// <summary>Jaccard similarity of token trigrams.</summary>
    public static double Similarity(MethodText a, MethodText b)
    {
        int common = a.Trigrams.Count < b.Trigrams.Count ? a.Trigrams.Count(b.Trigrams.Contains) : b.Trigrams.Count(a.Trigrams.Contains);
        int all = a.Trigrams.Count + b.Trigrams.Count - common;
        return all == 0 ? 0 : (double)common / all;
    }

    /// <summary>The part of this method that is present in both others.</summary>
    public double SharedBy(MethodText a, MethodText b) => Trigrams.Count == 0 ? 0
        : (double)Trigrams.Count(t => a.Trigrams.Contains(t) && b.Trigrams.Contains(t)) / Trigrams.Count;
}
