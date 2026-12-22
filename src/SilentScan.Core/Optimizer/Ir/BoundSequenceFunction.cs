using System.Globalization;

namespace SilentScan.Core.Optimizer.Ir;

public enum SequenceFunction
{
    RowNumber,
    Rank,
    DenseRank,
    Tile,
    PercentRank,
    CumulativeDistribution,
}

public sealed class BoundSequenceFunction(object arena, SequenceFunction function) : BoundOperator(arena, EmptyType, 1, 0)
{
    private const int InvalidTileCount = 4116;

    public override int ClassNo => ScalarClassNo.SecondSubquery;

    public SequenceFunction Function { get; } = function;

    public override BoundOperator Copy(object arena, ValueReferenceMap? map, ICopyEnvironment environment)
    {
        var copy = new BoundSequenceFunction(arena, Function);
        copy.CopyHeaderFrom(this);
        return copy;
    }

    public override void AfterCopy(BoundExpression node)
    {
    }

    public override bool DeriveType(BoundExpression node, ScalarDerivation derivation, bool raise)
    {
        ArgumentNullException.ThrowIfNull(node);
        ArgumentNullException.ThrowIfNull(derivation);
        if (node.Children.Any(child => child is { Operator.Type.Xvt: 0 }))
        {
            SetType(EmptyType);
            TypeDerived = true;
            return true;
        }

        if (Function == SequenceFunction.Tile && !IsTileCount(node.Children[0]!.Operator))
        {
            if (raise)
            {
                derivation.Errors.Report(new EngineError(InvalidTileCount, 16, 1));
            }

            return false;
        }

        var code = Function is SequenceFunction.PercentRank or SequenceFunction.CumulativeDistribution
            ? TdsTypeCode.SqlFloat
            : TdsTypeCode.BigInt;
        SetType(TypeInfoConstruction.Create(code, false));
        Coercibility = 0;
        TypeDerived = true;
        return true;
    }

    private static bool IsTileCount(BoundOperator count)
    {
        var integer = count.Type.Xvt is TdsTypeCode.TinyInt or TdsTypeCode.SmallInt or TdsTypeCode.SqlInt or TdsTypeCode.BigInt;
        if (count is not BoundConstant constant)
        {
            return integer;
        }

        if (integer)
        {
            return constant.Value.Value > 0;
        }

        return count.Type.Xvt is TdsTypeCode.SqlDecimal or TdsTypeCode.Numeric
            && count.Type.Scale == 0
            && decimal.TryParse(constant.Value.Text, NumberStyles.Number, CultureInfo.InvariantCulture, out var number)
            && number > 0;
    }
}
