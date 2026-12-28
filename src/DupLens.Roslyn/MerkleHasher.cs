using System.Buffers.Binary;
using System.Text;
using DupLens.Core;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using System.IO.Hashing;

namespace DupLens.Roslyn;

/// <summary>Merkle hashing over the normalized shape + raw token stream hashing (T1).
/// The parametric pass can also collect the Deckard-style subtree bag (subtrees of size ≥ q).</summary>
public static class MerkleHasher
{
    /// <summary>Computes ShapeHash (literal values kept) and ShapeHashP (literals placeholdered) in a
    /// SINGLE tree walk. Hashes are byte-identical to two separate HashTree passes.
    /// The subtree bag collects parametric hashes that also ignore the type arguments of calls: every subtree
    /// contains the hashes of its children, so without this one type changes the whole statement
    /// (AddScoped&lt;IOrders, Orders&gt;() against AddScoped&lt;IUsers, Users&gt;()). Exact hashes still see the types.</summary>
    public static (Hash128 Shape, Hash128 ShapeP) HashTreeDual(
        SyntaxNode node, Dictionary<Hash128, int>? bag = null, int minSubtreeSize = Detection.SubtreeMinSize)
    {
        var (shape, shapeP, _, _) = HashNodeOrTokenDual(node, bag, minSubtreeSize);
        return (shape, shapeP);
    }

    private static (Hash128 Shape, Hash128 ShapeP, Hash128 Subtree, int Size) HashNodeOrTokenDual(
        SyntaxNodeOrToken n, Dictionary<Hash128, int>? bag, int minSize)
    {
        var hN = new XxHash128();
        var hP = new XxHash128();
        var hS = new XxHash128();
        Span<byte> kind = stackalloc byte[2];
        BinaryPrimitives.WriteUInt16LittleEndian(kind, (ushort)n.RawKind);
        hN.Append(kind);
        hP.Append(kind);
        hS.Append(kind);

        int size = 1;
        if (n.IsToken)
        {
            var t = n.AsToken();
            AppendString(hN, t.ValueText);
            string canonical = CanonicalTokenText(t, parametric: true);
            AppendString(hP, canonical);
            AppendString(hS, canonical);
        }
        else
        {
            bool callTypes = n.AsNode() is TypeArgumentListSyntax { Parent: GenericNameSyntax name } && IsCalled(name);
            foreach (var child in n.ChildNodesAndTokens())
            {
                var (childN, childP, childS, childSize) = HashNodeOrTokenDual(child, bag, minSize);
                childN.WriteTo(hN);
                childP.WriteTo(hP);
                if (callTypes && child.IsNode) AppendString(hS, "$type");
                else childS.WriteTo(hS);
                size += childSize;
            }
        }

        Span<byte> digestN = stackalloc byte[16];
        Span<byte> digestP = stackalloc byte[16];
        Span<byte> digestS = stackalloc byte[16];
        hN.GetCurrentHash(digestN);
        hP.GetCurrentHash(digestP);
        hS.GetCurrentHash(digestS);
        var shape = Hash128.FromBytes(digestN);
        var shapeP = Hash128.FromBytes(digestP);
        var subtree = Hash128.FromBytes(digestS);
        if (!n.IsToken && bag is not null && size >= minSize)
            bag[subtree] = bag.GetValueOrDefault(subtree) + 1;
        return (shape, shapeP, subtree, size);
    }

    /// <summary>A generic name that is called: Get&lt;T&gt;(), x.Get&lt;T&gt;(), x?.Get&lt;T&gt;() or new Box&lt;T&gt;();
    /// Box&lt;T&gt;.Create() counts too.</summary>
    private static bool IsCalled(GenericNameSyntax name)
    {
        SyntaxNode called = name.Parent is MemberAccessExpressionSyntax or MemberBindingExpressionSyntax or QualifiedNameSyntax { Right: GenericNameSyntax }
            ? name.Parent : name;
        return called.Parent is InvocationExpressionSyntax || (called.Parent is ObjectCreationExpressionSyntax creation && creation.Type == called);
    }

    /// <summary>T1 fingerprint: original token values in order, trivia ignored.</summary>
    public static Hash128 HashTokenStream(SyntaxNode original)
    {
        var h = new XxHash128();
        foreach (var t in original.DescendantTokens())
        {
            if (t.IsKind(SyntaxKind.None) || t.IsKind(SyntaxKind.EndOfFileToken)) continue;
            AppendString(h, t.ValueText);
        }
        return Hash128.FromBytes(h.GetHashAndReset());
    }

    internal static void AppendString(XxHash128 h, string s)
    {
        var bytes = Encoding.UTF8.GetBytes(s);
        Span<byte> len = stackalloc byte[4];
        BinaryPrimitives.WriteInt32LittleEndian(len, bytes.Length);
        h.Append(len);
        h.Append(bytes);
    }

    public static string CanonicalTokenText(SyntaxToken t, bool parametric)
    {
        if (parametric)
        {
            switch (t.Kind())
            {
                case SyntaxKind.NumericLiteralToken: return "$lit:num";
                case SyntaxKind.StringLiteralToken:
                case SyntaxKind.Utf8StringLiteralToken:
                case SyntaxKind.SingleLineRawStringLiteralToken:
                case SyntaxKind.MultiLineRawStringLiteralToken:
                case SyntaxKind.Utf8SingleLineRawStringLiteralToken:
                case SyntaxKind.Utf8MultiLineRawStringLiteralToken: return "$lit:str";
                case SyntaxKind.CharacterLiteralToken: return "$lit:char";
                case SyntaxKind.TrueKeyword:
                case SyntaxKind.FalseKeyword: return "$lit:bool";
                case SyntaxKind.NullKeyword: return "$lit:null";
                case SyntaxKind.InterpolatedStringTextToken: return "$lit:istr";
            }
        }
        return t.ValueText;
    }
}
