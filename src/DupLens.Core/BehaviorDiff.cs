using System.Collections.Immutable;

namespace DupLens.Core;

public enum BehaviorCompat { Unknown, Equivalent, Extended, Different }

/// <summary>Compares ordered statement behavior summaries (0.7.0, IOperation layer).
/// Equivalent: identical sequences. Extended: one side adds only benign statements
/// (local declarations "D|", guards "G|") — gapped clones with guards/intermediate variables.
/// The verdict looks only at the other statements, so it does not depend on which method comes first.
/// Different: computational atoms substituted/reordered or an effectful statement added —
/// such pairs are informational (BehaviorDivergent), not logical clones.</summary>
public static class BehaviorDiff
{
    public static BehaviorCompat Classify(ImmutableArray<string> a, ImmutableArray<string> b) => Compare(a, b).Verdict;

    /// <summary>The verdict together with its explanation, which costs an alignment of both methods.</summary>
    public static BehaviorCompat Classify(ImmutableArray<string> a, ImmutableArray<string> b, out string diff)
    {
        var (verdict, first, second) = Compare(a, b);
        diff = "";
        if (verdict != BehaviorCompat.Different) return verdict;
        var (removed, added) = FirstUnmatched(first, second);
        diff = Describe(removed, added);
        return verdict;
    }

    private static (BehaviorCompat Verdict, string[] A, string[] B) Compare(ImmutableArray<string> a, ImmutableArray<string> b)
    {
        if (a.IsDefaultOrEmpty || b.IsDefaultOrEmpty) return (BehaviorCompat.Unknown, [], []);
        if (a.SequenceEqual(b, StringComparer.Ordinal)) return (BehaviorCompat.Equivalent, [], []);

        string[] first = [.. a.Where(s => !IsBenign(s))], second = [.. b.Where(s => !IsBenign(s))];
        return (first.SequenceEqual(second, StringComparer.Ordinal) ? BehaviorCompat.Extended : BehaviorCompat.Different, first, second);
    }

    private static bool IsBenign(string summary) =>
        summary.StartsWith("D|", StringComparison.Ordinal) || summary.StartsWith("G|", StringComparison.Ordinal);

    private static string Describe(string? a, string? b)
    {
        if (a is not null && b is not null)
        {
            var ta = a.Split(' ');
            var tb = b.Split(' ');
            for (int i = 0; i < Math.Min(ta.Length, tb.Length); i++)
                if (!string.Equals(ta[i], tb[i], StringComparison.Ordinal))
                    return Strings.Behavior_Atoms.With(ta[i], tb[i]);
            return Strings.Behavior_Structure;
        }
        string side = a ?? b!;
        return Strings.Behavior_Added.With(side.Split(' ').FirstOrDefault(t => t.StartsWith("Call:", StringComparison.Ordinal)) ?? side[..Math.Min(40, side.Length)]);
    }

    private const int MaxLcsCells = 4_000_000;

    /// <summary>The first statement of each side left without a match by LCS. Only the explanation depends on it.</summary>
    private static (string? A, string? B) FirstUnmatched(ReadOnlySpan<string> a, ReadOnlySpan<string> b)
    {
        int prefix = a.CommonPrefixLength(b, StringComparer.Ordinal);
        a = a[prefix..];
        b = b[prefix..];
        while (a.Length > 0 && b.Length > 0 && a[^1] == b[^1])
        {
            a = a[..^1];
            b = b[..^1];
        }
        int n = a.Length, m = b.Length;
        if (n == 0 || m == 0 || (long)(n + 1) * (m + 1) > MaxLcsCells) return (n > 0 ? a[0] : null, m > 0 ? b[0] : null);

        var dp = new int[n + 1, m + 1];
        for (int i = n - 1; i >= 0; i--)
            for (int j = m - 1; j >= 0; j--)
                dp[i, j] = a[i] == b[j] ? dp[i + 1, j + 1] + 1 : Math.Max(dp[i + 1, j], dp[i, j + 1]);

        string? firstA = null, firstB = null;
        int x = 0, y = 0;
        while (x < n && y < m)
        {
            if (a[x] == b[y]) { x++; y++; }
            else if (dp[x + 1, y] >= dp[x, y + 1]) { firstA ??= a[x]; x++; }
            else { firstB ??= b[y]; y++; }
        }
        return (firstA ?? (x < n ? a[x] : null), firstB ?? (y < m ? b[y] : null));
    }
}
