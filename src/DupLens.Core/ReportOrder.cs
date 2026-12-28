namespace DupLens.Core;

/// <summary>One order of methods for the whole scan. It decides which method of a pair comes first and which of equal results
/// is taken, so it must depend on the methods alone. Names keep it the same on every system and methods of a class together.</summary>
internal sealed class ReportOrder : IComparer<UnitInfo>
{
    public static ReportOrder Instance { get; } = new();

    public int Compare(UnitInfo? x, UnitInfo? y)
    {
        if (x is null || y is null) return (x is null ? 0 : 1) - (y is null ? 0 : 1);
        int order = string.CompareOrdinal(x.ProjectName, y.ProjectName);
        if (order == 0) order = string.CompareOrdinal(x.SymbolKey, y.SymbolKey);
        if (order == 0) order = string.CompareOrdinal(x.FilePath, y.FilePath);
        return order == 0 ? x.StartOffset.CompareTo(y.StartOffset) : order;
    }
}
