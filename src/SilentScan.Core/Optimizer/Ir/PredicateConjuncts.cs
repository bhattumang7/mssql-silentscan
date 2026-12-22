namespace SilentScan.Core.Optimizer.Ir;

public interface ILogicalOperator
{
    int LogicalKind { get; }
}

public interface IConstantOperator
{
    byte ConstantTypeCode { get; }

    byte ConstantState { get; }

    byte ConstantByte { get; }
}

public interface IComparisonOperatorNode
{
    int ComparisonCode { get; }
}

public interface IColumnOperator
{
    ColRefId? Column { get; }
}

public static class PredicateConjuncts
{
    public const int LogicalClassNo = 0x59;

    public const int ComparisonClassNo = 0x64;

    private const int ConjunctionKind = 0;

    private const byte BitTypeCode = 0x68;

    private const byte AbsentValueState = 3;

    private const int EqualCode = 2;

    private const int NullSafeEqualCode = 0x42;

    private const int ComparedSides = 2;

    public static void Collect(EngineExpr expr, ICollection<EngineExpr> output)
    {
        ArgumentNullException.ThrowIfNull(expr);
        ArgumentNullException.ThrowIfNull(output);

        if (expr.Operator.ClassNo == LogicalClassNo && ((ILogicalOperator)expr.Operator).LogicalKind == ConjunctionKind)
        {
            foreach (var child in expr.Children)
            {
                output.Add(child);
            }

            return;
        }

        if (expr.Operator.ClassNo == ScalarClassNo.Constant && IsDroppedConstant((IConstantOperator)expr.Operator))
        {
            return;
        }

        output.Add(expr);
    }

    public static bool IsEquality(EngineExpr expr)
    {
        ArgumentNullException.ThrowIfNull(expr);

        return expr.Operator.ClassNo == ComparisonClassNo
            && ((IComparisonOperatorNode)expr.Operator).ComparisonCode is EqualCode or NullSafeEqualCode;
    }

    public static void ExtractKeyColumns(
        IReadOnlyList<EngineExpr> predicates,
        ColRefSet keyColumns,
        Func<EngineExpr, ColRefSet> usedColumns,
        IList<ColRefId> output)
    {
        ArgumentNullException.ThrowIfNull(predicates);
        ArgumentNullException.ThrowIfNull(usedColumns);
        ArgumentNullException.ThrowIfNull(output);

        foreach (var predicate in predicates)
        {
            if (!IsEquality(predicate))
            {
                continue;
            }

            for (var side = 0; side < ComparedSides; side++)
            {
                var child = predicate.Children[side];
                if (child.Operator.ClassNo != ScalarClassNo.Identifier
                    || ((IColumnOperator)child.Operator).Column is not { } column
                    || !keyColumns.Contains(column))
                {
                    continue;
                }

                if (!usedColumns(predicate.Children[1 - side]).Overlaps(keyColumns) && !output.Contains(column))
                {
                    output.Add(column);
                }

                break;
            }
        }
    }

    private static bool IsDroppedConstant(IConstantOperator constant) =>
        constant.ConstantTypeCode == BitTypeCode && constant.ConstantState != AbsentValueState && constant.ConstantByte != 0;
}
