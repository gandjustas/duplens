using System.Buffers.Binary;
using System.Collections.Immutable;
using System.IO.Hashing;
using System.Text;
using DupLens.Core;

namespace DupLens.Tests.Unit;

/// <summary>Builds ExtractedUnits from raw token-text streams for algorithm tests (no Roslyn).</summary>
internal static class TestUnits
{
    public static Hash128 H(string s)
    {
        var h = new XxHash128();
        h.Append(Encoding.UTF8.GetBytes(s));
        return Hash128.FromBytes(h.GetHashAndReset());
    }

    private static ushort KindOf(string t) =>
        (ushort)(BinaryPrimitives.ReadUInt64LittleEndian(XxHash64.Hash(Encoding.UTF8.GetBytes(t))) % 60000);

    public static ExtractedUnit FromTokens(
        string name, string[] texts,
        Hash128? contentSig = null, string[]? api = null,
        string? file = null, int startLine = 1, string project = "P")
    {
        var tokens = texts.Select((t, i) => new NormToken(KindOf(t), t, i)).ToImmutableArray();
        var fps = Winnowing.Compute(tokens);
        var bag = Bag(tokens);
        var info = new UnitInfo(
            file ?? $"/src/{name}.cs", project, "net10.0", $"M:{name}", UnitKind.Method,
            "Owner", name, 0, texts.Length * 4, startLine, startLine + texts.Length,
            texts.Length, Math.Max(1, texts.Length / 4), false);
        return new ExtractedUnit(info, H(name + "|raw"), H(name + "|shape"), H(name + "|shapeP"),
            contentSig ?? H("content"), tokens, bag, fps, (api ?? []).ToImmutableArray(),
            ImmutableArray<SymbolRef>.Empty, Behavior: []);
    }

    /// <summary>Subtree-bag proxy: hashes of every 8-token window (behaves like subtrees under edits).</summary>
    private static ImmutableArray<Hash128> Bag(ImmutableArray<NormToken> tokens)
    {
        var list = new List<Hash128>();
        for (int i = 0; i + Detection.SubtreeMinSize <= tokens.Length; i++)
        {
            var h = new XxHash128();
            for (int j = i; j < i + Detection.SubtreeMinSize; j++)
                h.Append(Encoding.UTF8.GetBytes(tokens[j].Text));
            list.Add(Hash128.FromBytes(h.GetHashAndReset()));
        }
        return list.OrderBy(x => x.Hi).ThenBy(x => x.Lo).ToImmutableArray();
    }

    public static string[] Stream(int n, int seed) =>
        Enumerable.Range(0, n).Select(i => ((i * 31 + seed) % 97).ToString(System.Globalization.CultureInfo.InvariantCulture)).ToArray();
}
