using SilentScan.Core.Optimizer.Ir;

namespace SilentScan.Core.Optimizer.Engine.Rules;

public sealed record IndexStrategyReferencedColumns(ColRefSet Columns, bool HasExpressionColumn);

public static class IndexStrategyColumnAnalysis
{
    private const byte VirtualClass = 0x2f;
    private const byte FlaggedClass = 0x23;
    private const byte SecondFlaggedClass = 0x2e;
    private const byte HighestMaskedClass = 0x3b;
    private const ulong ReferencedClassMask = 0x0ff0801000000000UL;
    private const int ConversionOperator = 0x60;
    private const int ConstantOperator = 0x62;
    private const int ColumnReferenceOperator = 0x63;
    private const byte UnicodeCharacterType = 239;
    private const byte UnicodeVaryingCharacterType = 231;

    public static bool IsReferenced(IndexStrategyColumnRef column)
    {
        ArgumentNullException.ThrowIfNull(column);

        if (column.ValueClass == FlaggedClass && !column.HasClassFlag40000)
        {
            return true;
        }

        if (column.ValueClass is 0x25 or 0x26 || column.ReportsExpression)
        {
            return true;
        }

        if (column.ValueClass <= HighestMaskedClass && (ReferencedClassMask & (1UL << column.ValueClass)) != 0)
        {
            return true;
        }

        return column.ValueClass is FlaggedClass or SecondFlaggedClass && column.HasClassFlag40000;
    }

    public static bool IsPredicateColumn(IndexStrategyColumnRef column)
    {
        ArgumentNullException.ThrowIfNull(column);

        if (column.ValueClass == FlaggedClass && !column.HasClassFlag40000)
        {
            return true;
        }

        return column.ValueClass is 0x25 or 0x26
            || column.ReportsExpression
            || column.ValueClass == VirtualClass
            || column.IsVirtualColumn;
    }

    public static bool IsNullRejectedCandidate(IndexStrategyColumnRef column)
    {
        ArgumentNullException.ThrowIfNull(column);

        return column.IsBaseTableColumn
            || column.ReportsExpression
            || column.ValueClass == VirtualClass
            || column.IsVirtualColumn;
    }

    public static IndexStrategyReferencedColumns CollectReferencedColumns(IReadOnlyList<IndexStrategyColumnRef> required)
    {
        ArgumentNullException.ThrowIfNull(required);

        var columns = ColRefSet.Empty;
        var hasExpression = false;
        foreach (var column in required)
        {
            if (IsReferenced(column) && column.OwnedByTable)
            {
                columns = columns.Add(column.Column);
            }

            hasExpression |= column.ReportsExpression;
        }

        return new IndexStrategyReferencedColumns(columns, hasExpression);
    }

    public static bool HasEveryMandatoryColumn(IReadOnlyList<ColRefId?>? mandatory, ColRefSet output)
    {
        if (mandatory is null)
        {
            return false;
        }

        foreach (var column in mandatory)
        {
            if (column is not { } id || !output.Contains(id))
            {
                return false;
            }
        }

        return true;
    }

    public static IReadOnlySet<int> CollectNonWideningComputedColumns(
        IndexStrategyTableFacts table,
        byte contextFlags63)
    {
        ArgumentNullException.ThrowIfNull(table);

        var result = new SortedSet<int>();
        if ((contextFlags63 & 1) != 0
            || table.ComputedColumns is not { Count: > 0 } computed
            || (table.FlagsD9 & 8) != 0)
        {
            return result;
        }

        foreach (var column in computed)
        {
            if (column.ValueClass != VirtualClass && !ReducesToColumnOrConstant(column.Expression))
            {
                result.Add(column.Ordinal);
            }
        }

        return result;
    }

    private static bool ReducesToColumnOrConstant(IndexStrategyComputedExpression expression)
    {
        var current = expression;
        while (current.OperatorId == ConversionOperator)
        {
            if (current.Arguments.Count > 1 && current.Arguments[1].OperatorId != ConstantOperator)
            {
                return false;
            }

            var source = current.Arguments[0];
            if (!IsUnicodeCharacter(source.TypeId)
                || !IsUnicodeCharacter(current.TypeId)
                || source.Length > current.Length)
            {
                return false;
            }

            current = source;
        }

        return current.OperatorId switch
        {
            ConstantOperator => true,
            ColumnReferenceOperator => !current.HasColumnReference || !current.ColumnReferenceHasDefinition,
            _ => false,
        };
    }

    private static bool IsUnicodeCharacter(byte typeId) =>
        typeId is UnicodeCharacterType or UnicodeVaryingCharacterType;
}
