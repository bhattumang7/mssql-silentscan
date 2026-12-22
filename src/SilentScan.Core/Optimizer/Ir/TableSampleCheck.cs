namespace SilentScan.Core.Optimizer.Ir;

public readonly record struct SampleOperand(bool IsConstant, byte Xvt, byte Scale, double Value);

public sealed record TableSampleFacts
{
    public bool IsPlainTable { get; init; } = true;

    public bool IsExternal { get; init; }

    public bool IsMemoryOptimized { get; init; }

    public bool IsStatisticsQuery { get; init; }

    public bool QueryHasErrors { get; init; }

    public bool SizeIsPercent { get; init; }

    public SampleOperand? Size { get; init; }

    public SampleOperand? Seed { get; init; }
}

public static class TableSampleCheck
{
    public const int MemoryOptimizedUnsupported = 10794;

    public const int NotAPlainTable = 494;

    public const int ExternalTable = 481;

    public const int PercentOutOfRange = 476;

    public const int NotAnInteger = 477;

    public const int NotPositive = 479;

    private const byte TinyInt = 0x30;

    private const byte SmallInt = 0x34;

    private const byte Int = 0x38;

    private const byte BigInt = 0x7f;

    private const byte Numeric = 0x6c;

    private const double MaxPercent = 100.0;

    public static int? FirstError(TableSampleFacts facts)
    {
        ArgumentNullException.ThrowIfNull(facts);
        if (facts.Size is { } size)
        {
            if (!facts.IsStatisticsQuery && facts.IsMemoryOptimized)
            {
                return MemoryOptimizedUnsupported;
            }

            if (!facts.IsPlainTable)
            {
                return NotAPlainTable;
            }

            if (facts.IsExternal)
            {
                return ExternalTable;
            }

            if (ValueError(size, facts.SizeIsPercent, facts.QueryHasErrors) is { } sizeError)
            {
                return sizeError;
            }
        }

        return facts.Seed is { } seed ? ValueError(seed, false, facts.QueryHasErrors) : null;
    }

    private static int? ValueError(SampleOperand operand, bool percent, bool queryHasErrors)
    {
        if (queryHasErrors)
        {
            return null;
        }

        if (percent)
        {
            return operand.IsConstant && (operand.Value > MaxPercent || operand.Value < 0.0) ? PercentOutOfRange : null;
        }

        if (!IsAcceptedInteger(operand))
        {
            return NotAnInteger;
        }

        return operand.IsConstant && operand.Value <= 0 ? NotPositive : null;
    }

    private static bool IsAcceptedInteger(SampleOperand operand)
    {
        if (!operand.IsConstant && operand.Xvt == 0)
        {
            return true;
        }

        return operand.Xvt switch
        {
            TinyInt or SmallInt or Int or BigInt => true,
            Numeric => operand.Scale == 0,
            _ => false,
        };
    }
}
