using DupLens.Roslyn;

namespace DupLens.Tests.Unit;

public class TargetFrameworkOrderTests
{
    [Test]
    public async Task TfmRank_OrdersFromOldToNew()
    {
        string[] expected =
        [
            "unknown", "netstandard1.6", "netstandard2.0", "netstandard2.1", "net35", "net40", "net462", "net47", "net472", "net48", "net481",
            "netcoreapp2.1", "netcoreapp3.1", "net5.0", "net8.0-windows", "net9.0", "net10.0", "net11.0",
        ];
        var actual = expected.Reverse().OrderBy(SolutionLoader.TfmRank).ToList();
        await Assert.That(actual.SequenceEqual(expected)).IsTrue().Because(string.Join(" < ", actual));
    }
}
