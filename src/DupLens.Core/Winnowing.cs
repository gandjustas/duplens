using System.Buffers.Binary;
using System.Collections.Immutable;
using System.IO.Hashing;
using System.Text;

namespace DupLens.Core;

/// <summary>MOSS-style winnowing over the normalized token stream: k-gram hashes, window minimum
/// (rightmost on tie), deduplicated selections → density ~2/(w+1).</summary>
public static class Winnowing
{
    public static ImmutableArray<WinnowFingerprint> Compute(
        ImmutableArray<NormToken> tokens, int k = Detection.WinnowK, int w = Detection.WinnowW)
    {
        if (tokens.IsDefaultOrEmpty || tokens.Length < k || w < 1) return [];

        // Encode each token once; every token participates in up to k k-grams.
        var kinds = new ushort[tokens.Length];
        var texts = new byte[tokens.Length][];
        for (int i = 0; i < tokens.Length; i++)
        {
            kinds[i] = tokens[i].Kind;
            texts[i] = Encoding.UTF8.GetBytes(tokens[i].Text);
        }

        int n = tokens.Length - k + 1;
        var hashes = new ulong[n];
        for (int i = 0; i < n; i++)
            hashes[i] = KGramHash(kinds, texts, i, k);

        var fps = new List<WinnowFingerprint>();
        int lastPos = -1;
        for (int i = 0; i + w <= n; i++)
        {
            int minIdx = i;
            for (int j = i + 1; j < i + w; j++)
                if (hashes[j] <= hashes[minIdx]) minIdx = j;
            if (minIdx != lastPos)
            {
                fps.Add(new WinnowFingerprint(hashes[minIdx], minIdx));
                lastPos = minIdx;
            }
        }
        return [.. fps];
    }

    private static ulong KGramHash(ushort[] kinds, byte[][] texts, int start, int k)
    {
        var h = new XxHash64();
        Span<byte> buf = stackalloc byte[6];
        for (int i = start; i < start + k; i++)
        {
            BinaryPrimitives.WriteUInt16LittleEndian(buf[..2], kinds[i]);
            BinaryPrimitives.WriteInt32LittleEndian(buf[2..], texts[i].Length);
            h.Append(buf);
            h.Append(texts[i]);
        }
        return BinaryPrimitives.ReadUInt64LittleEndian(h.GetHashAndReset());
    }
}
