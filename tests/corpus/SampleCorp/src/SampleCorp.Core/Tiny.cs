namespace SampleCorp.Core;

/// <summary>Below size thresholds — must NOT become units.</summary>
public sealed class Tiny
{
    public int Inc(int x) => x + 1;
    public int Dec(int x) => x - 1;
}
