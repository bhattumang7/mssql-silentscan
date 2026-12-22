using SilentScan.Core.Optimizer.Ir;

namespace SilentScan.Core.Optimizer.Engine.Rules;

public sealed record IndexStrategyConvertedColumns(
    Func<IndexStrategyOperand, ColRefId?> Implicit,
    Func<IndexStrategyOperand, ColRefId?> Safe);

public sealed record IndexStrategyCompareMode(bool AnyOperator, bool RangeOnly, bool ImplicitConvert, bool SafeConvert)
{
    public static IndexStrategyCompareMode Seek { get; } = new(false, true, false, true);
}

public sealed record IndexStrategySimpleComparison(ColRefId Column, int ComparisonType, IndexStrategyOperand Other);

public static class IndexStrategySimpleCompare
{
    private const int ComparisonOperator = 0x64;
    private const int ColumnReferenceOperator = 0x63;
    private const byte MemoryOptimizedTableFlag = 2;

    public static int Reverse(int comparisonType) => comparisonType switch
    {
        1 => 4,
        4 => 1,
        3 => 6,
        6 => 3,
        2 or 5 or 0x25 or 0x42 or 0xc0 => comparisonType,
        _ => 0,
    };

    public static IndexStrategySimpleComparison? Match(
        IndexStrategyConjunct conjunct,
        IndexStrategyTableFacts table,
        IndexStrategyConvertedColumns converted,
        IndexStrategyCompareMode mode)
    {
        ArgumentNullException.ThrowIfNull(conjunct);
        ArgumentNullException.ThrowIfNull(table);
        ArgumentNullException.ThrowIfNull(converted);
        ArgumentNullException.ThrowIfNull(mode);

        var type = conjunct.ComparisonType ?? 0;
        if (conjunct.Values.Count < 2
            || !mode.AnyOperator
            && (conjunct.OperatorId != ComparisonOperator
                || mode.RangeOnly && type is not (1 or 2 or 3 or 4 or 6 or 0x42)))
        {
            return null;
        }

        var safe = mode.SafeConvert && (table.FlagsD2 & MemoryOptimizedTableFlag) != 0;
        var other = conjunct.Values[1];
        var column = ColumnOf(conjunct.Values[0], converted, mode.ImplicitConvert, safe);
        if (column is null)
        {
            other = conjunct.Values[0];
            column = ColumnOf(conjunct.Values[1], converted, mode.ImplicitConvert, safe);
            type = Reverse(type);
        }

        if (column is not { } found || !mode.AnyOperator && !other.UsedColumns.Intersect(table.Columns).IsEmpty)
        {
            return null;
        }

        return new IndexStrategySimpleComparison(found, type, other);
    }

    private static ColRefId? ColumnOf(
        IndexStrategyOperand operand,
        IndexStrategyConvertedColumns converted,
        bool implicitConvert,
        bool safe)
    {
        if (operand is { OperatorId: ColumnReferenceOperator, Column: { OwnedByTable: true } direct })
        {
            return direct.Column;
        }

        return (implicitConvert ? converted.Implicit(operand) : null) ?? (safe ? converted.Safe(operand) : null);
    }
}
