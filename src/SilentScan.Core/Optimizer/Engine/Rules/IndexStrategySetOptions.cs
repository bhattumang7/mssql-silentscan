namespace SilentScan.Core.Optimizer.Engine.Rules;

public sealed record IndexStrategySetOptions(
    bool AnsiNulls,
    bool QuotedIdentifier,
    bool ConcatNullYieldsNull,
    bool AnsiWarnings,
    bool AnsiPadding,
    bool NumericRoundAbort)
{
    public bool AllowsFilteredIndex => FailingOptions == 0;

    public int FailingOptions =>
        (AnsiNulls ? 0 : 0x1)
        | (QuotedIdentifier ? 0 : 0x2)
        | (ConcatNullYieldsNull ? 0 : 0x4)
        | (AnsiWarnings ? 0 : 0x8)
        | (AnsiPadding ? 0 : 0x10)
        | (NumericRoundAbort ? 0x20 : 0);
}
