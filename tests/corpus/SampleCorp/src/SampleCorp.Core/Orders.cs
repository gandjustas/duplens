namespace SampleCorp.Core;

public sealed record OrderLine(string Sku, decimal Price, int Qty);

public sealed class OrderService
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
