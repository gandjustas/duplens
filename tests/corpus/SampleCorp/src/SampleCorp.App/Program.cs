using SampleCorp.Core;

namespace SampleCorp.App;

public static class Program
{
    public static void Main()
    {
        var service = new OrderService();
        var total = service.CalculateTotal(new[] { new OrderLine("A", 10m, 2) });
        Console.WriteLine(total);
    }
}

/// <summary>T1: verbatim copy of OrderService.CalculateTotal (different class/project).</summary>
public sealed class LegacyPricing
{
    public decimal CalculateTotal(IEnumerable<OrderLine> lines)
    {
        decimal total = 0m;
        foreach (var line in lines)
        {
            if (line.Qty <= 0)
            {
                continue;
            }
            decimal amount = line.Price * line.Qty;
            total = total + amount;
        }
        return Math.Round(total, 2);
    }
}
