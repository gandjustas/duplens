using System.Buffers.Binary;
using System.IO.Hashing;

namespace DupLens.Core;

/// <summary>MinHash signatures over the distinct subtree-hash set + banded LSH candidate generation.
/// Deterministic universal hashing ((a·x + b) mod p, p = 2^61−1) with a fixed seed.</summary>
public static class MinHashLsh
{
    private const ulong Prime = (1UL << 61) - 1;
    private static readonly (ulong A, ulong B)[] Perms = BuildPerms();

    public static ulong[] Signature(IReadOnlyCollection<Hash128> distinctBag)
    {
        var sig = new ulong[Detection.MinHashPerms];
        Array.Fill(sig, ulong.MaxValue);
        foreach (var h in distinctBag)
        {
            ulong x = h.Hi ^ h.Lo;
            for (int i = 0; i < Perms.Length; i++)
            {
                ulong v = (ulong)(((UInt128)Perms[i].A * x + Perms[i].B) % Prime);
                if (v < sig[i]) sig[i] = v;
            }
        }
        return sig;
    }

    /// <summary>Pairs sharing at least one LSH bucket. Oversized buckets are skipped (see Detection).</summary>
    public static HashSet<(int A, int B)> CandidatePairs(IReadOnlyList<ulong[]> signatures)
    {
        var pairs = new HashSet<(int, int)>();
        for (int band = 0; band < Detection.LshBands; band++)
        {
            var buckets = new Dictionary<ulong, List<int>>();
            for (int i = 0; i < signatures.Count; i++)
            {
                ulong key = BandHash(signatures[i], band);
                if (!buckets.TryGetValue(key, out var list))
                    buckets[key] = list = [];
                list.Add(i);
            }
            foreach (var list in buckets.Values)
            {
                if (list.Count < 2 || list.Count > Detection.MaxBucketSize) continue;
                for (int a = 0; a < list.Count; a++)
                    for (int b = a + 1; b < list.Count; b++)
                        pairs.Add((list[a], list[b]));
            }
        }
        return pairs;
    }

    private static ulong BandHash(ulong[] sig, int band)
    {
        var h = new XxHash64();
        Span<byte> buf = stackalloc byte[8];
        BinaryPrimitives.WriteInt32LittleEndian(buf[..4], band);
        h.Append(buf[..4]);
        for (int r = 0; r < Detection.LshRows; r++)
        {
            BinaryPrimitives.WriteUInt64LittleEndian(buf, sig[band * Detection.LshRows + r]);
            h.Append(buf);
        }
        return BinaryPrimitives.ReadUInt64LittleEndian(h.GetHashAndReset());
    }

    private static (ulong A, ulong B)[] BuildPerms()
    {
        var perms = new (ulong, ulong)[Detection.MinHashPerms];
        ulong state = 0x9E3779B97F4A7C15;
        ulong Next()
        {
            state += 0x9E3779B97F4A7C15;
            ulong z = state;
            z = (z ^ (z >> 30)) * 0xBF58476D1CE4E5B9;
            z = (z ^ (z >> 27)) * 0x94D049BB133111EB;
            return z ^ (z >> 31);
        }
        for (int i = 0; i < perms.Length; i++)
            perms[i] = (Next() % (Prime - 1) + 1, Next() % Prime);
        return perms;
    }
}
