namespace SilentScan.Core.Optimizer.Ir;

public interface ICodePages
{
    int CodePageOfCollation(int collationWord);
}

public interface IAnsiPaddingSetting
{
    bool AnsiPaddingOn { get; }
}

public interface ILineContextSource
{
    LineNumberContext LineContext { get; }
}

public interface IStackBudget
{
    ulong AvailableStackBytes { get; }
}
