namespace SampleCorp.Core;

/// <summary>T2p pair: identical shape, only the rate literal differs → parameterize.</summary>
public sealed class PricingRules
{
    public decimal ApplyStandardDiscount(decimal amount)
    {
        if (amount <= 0m)
        {
            return 0m;
        }
        decimal rate = 0.20m;
        decimal discount = amount * rate;
        decimal result = amount - discount;
        return Math.Round(result, 2);
    }

    public decimal ApplyVipDiscount(decimal amount)
    {
        if (amount <= 0m)
        {
            return 0m;
        }
        decimal rate = 0.15m;
        decimal discount = amount * rate;
        decimal result = amount - discount;
        return Math.Round(result, 2);
    }
}
