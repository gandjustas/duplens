namespace SemanticCases;

// A and B are copies. C has the same behavior for non-null input.
// D computes a different quantity despite the same loop and rounding.
internal static class Totals
{
    internal static decimal A(decimal[] values)
    {
        decimal total = 0;
        foreach (decimal value in values)
        {
            if (value <= 0) continue;
            total += Math.Round(value, 2);
        }
        return Math.Round(total, 2);
    }

    internal static decimal B(decimal[] values)
    {
        decimal total = 0;
        foreach (decimal value in values)
        {
            if (value <= 0) continue;
            total += Math.Round(value, 2);
        }
        return Math.Round(total, 2);
    }

    internal static decimal C(decimal[] values)
    {
        decimal total = 0;
        for (int i = 0; i < values.Length; i++)
        {
            decimal value = values[i];
            if (value > 0)
                total += Math.Round(value, 2);
        }
        return Math.Round(total, 2);
    }

    internal static decimal D(decimal[] values)
    {
        decimal maximum = 0;
        foreach (decimal value in values)
        {
            if (value <= 0) continue;
            maximum = Math.Max(maximum, Math.Round(value, 2));
        }
        return Math.Round(maximum, 2);
    }
}
