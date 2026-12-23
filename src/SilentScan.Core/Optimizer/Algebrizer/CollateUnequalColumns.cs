using SilentScan.Core.Optimizer.Ir;
using SilentScan.Core.Rules;
using SilentScan.Core.TypeInference;

namespace SilentScan.Core.Optimizer.Algebrizer;

public static class CollateUnequalColumns
{
    private static readonly HashSet<string> CaseShapedFunctions = new(StringComparer.OrdinalIgnoreCase)
    {
        "COALESCE", "IIF", "NULLIF",
    };

    public static ColRefSet Derive(ScalarOp op, ColRefTable colTable)
    {
        ArgumentNullException.ThrowIfNull(op);
        ArgumentNullException.ThrowIfNull(colTable);

        return op switch
        {
            ScaIntrinsic function when CaseShapedFunctions.Contains(function.FunctionName) => Union(function.Arguments, colTable),
            ScaIntrinsic or ScaLike or ScaSubquery => op.UsedColRefs(),
            ScaConvert convert => KeepsEquality(TypeOf(convert.Child, colTable), convert.TargetType)
                ? Derive(convert.Child, colTable)
                : convert.Child.UsedColRefs(),
            ScaComp comparison => Operands([comparison.Left, comparison.Right], colTable),
            ScaBetween between => Operands([between.Column, between.Low, between.High], colTable),
            ScaInList list => Operands([list.Column, .. list.Values], colTable),
            ScaArithmetic arithmetic => Operands([arithmetic.Left, arithmetic.Right], colTable),
            ScaLogical logical => Union(logical.Children, colTable),
            ScaIsNull isNull => Derive(isNull.Child, colTable),
            ScaCollate collate => Derive(collate.Child, colTable),
            ScaCase cases => Union(cases.Branches.SelectMany<ScaCaseBranch, ScalarOp>(branch => [branch.When, branch.Then]), colTable)
                .Union(cases.Else is null ? ColRefSet.Empty : Derive(cases.Else, colTable)),
            _ => ColRefSet.Empty,
        };
    }

    public static bool IsConvertedUnequally(SqlType? type, SqlType? comparedWith) =>
        type is not null
        && comparedWith is not null
        && ConversionModel.PrecedenceRank(type.Category) < ConversionModel.PrecedenceRank(comparedWith.Category)
        && !KeepsEquality(type, comparedWith);

    private static ColRefSet Union(IEnumerable<ScalarOp> operands, ColRefTable colTable) =>
        operands.Aggregate(ColRefSet.Empty, (set, operand) => set.Union(Derive(operand, colTable)));

    private static ColRefSet Operands(IReadOnlyList<ScalarOp> operands, ColRefTable colTable)
    {
        var result = Union(operands, colTable);
        foreach (var operand in operands.OfType<ScaColRef>())
        {
            var type = colTable.Get(operand.ColRef).Type;
            if (operands.Any(other => IsConvertedUnequally(type, TypeOf(other, colTable))))
            {
                result = result.Add(operand.ColRef);
            }
        }

        return result;
    }

    private static SqlType? TypeOf(ScalarOp op, ColRefTable colTable) => op switch
    {
        ScaColRef column => colTable.Get(column.ColRef).Type,
        ScaConst constant => constant.Type,
        ScaParam parameter => parameter.Type,
        ScaConvert convert => convert.TargetType,
        _ => null,
    };

    private static bool KeepsEquality(SqlType? from, SqlType to)
    {
        if (from is null)
        {
            return false;
        }

        if (IsNumberWithoutBit(from.Category) && IsNumberWithoutBit(to.Category))
        {
            return true;
        }

        return SqlTypeInfo.From(from, from.Collation?.Name) is { } source
            && SqlTypeInfo.From(to, to.Collation?.Name ?? from.Collation?.Name) is { } target
            && SafeConversion.Check(source, target, new BindSession());
    }

    private static bool IsNumberWithoutBit(SqlTypeCategory category) =>
        category is SqlTypeCategory.TinyInt or SqlTypeCategory.SmallInt or SqlTypeCategory.Int or SqlTypeCategory.BigInt
            or SqlTypeCategory.Real or SqlTypeCategory.Float or SqlTypeCategory.Money or SqlTypeCategory.SmallMoney
            or SqlTypeCategory.Decimal;
}
