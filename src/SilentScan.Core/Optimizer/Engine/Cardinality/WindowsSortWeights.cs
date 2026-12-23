namespace SilentScan.Core.Optimizer.Engine.Cardinality;

internal sealed class WindowsSortWeights
{
    public const int CodeUnits = 0x10000;

    private readonly uint[] _entries;

    public WindowsSortWeights(uint[] entries)
    {
        if (entries.Length != CodeUnits)
        {
            throw new ArgumentException("A sort weight table holds one entry per code unit.", nameof(entries));
        }

        _entries = entries;
    }

    public static ISortWeightSource Source { get; set; } = new NoSortWeights();

    public uint this[char unit] => _entries[unit];
}

internal interface ISortWeightSource
{
    WindowsSortWeights? Find(int version);
}

internal sealed class NoSortWeights : ISortWeightSource
{
    public WindowsSortWeights? Find(int version) => null;
}
