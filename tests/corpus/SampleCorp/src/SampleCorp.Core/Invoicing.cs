namespace SampleCorp.Core;

/// <summary>T2 clone of OrderService.CalculateTotal: renamed method/locals/params, same types and literals.</summary>
public sealed class InvoiceService
{
    public decimal ComputeAmount(IEnumerable<OrderLine> rows)
    {
        decimal sum = 0m;
        foreach (var row in rows)
        {
            if (row.Qty <= 0)
            {
                continue;
            }
            decimal value = row.Price * row.Qty;
            sum = sum + value;
        }
        return Math.Round(sum, 2);
    }
}
