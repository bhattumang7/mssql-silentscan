using System.Globalization;
using Microsoft.SqlServer.TransactSql.ScriptDom;
using SilentScan.Core.Optimizer.Algebrizer;
using SilentScan.Core.Optimizer.Ir;
using SilentScan.Core.Parsing;
using SilentScan.Core.TypeInference;

namespace SilentScan.Core.Optimizer.Engine.Migration;

public static class WriteLossDomainBridge
{
    public static bool IsProvablySafeFromUnicodeLoss(ScalarExpression? expr, SqlType target)
    {
        ArgumentNullException.ThrowIfNull(target);
        if (expr is null || !target.IsStringFamily)
        {
            return false;
        }

        var domain = AnalyzeExpression(expr);
        return domain is not null && domain.AsciiOnlyProvenance;
    }

    public static bool IsProvablyWithinStringLength(ScalarExpression? expr, SqlType target, int bytesPerCharacter = 1)
    {
        ArgumentNullException.ThrowIfNull(target);
        if (expr is null || !target.IsStringFamily || target.IsMax || target.Length is not { } tgtLen)
        {
            return false;
        }

        var domain = AnalyzeExpression(expr);
        return domain?.MaxCharLength is { } maxLen && (long)maxLen * bytesPerCharacter <= tgtLen;
    }

    private static ValueDomainInfo? AnalyzeExpression(ScalarExpression expr)
    {
        var colRefs = new ColRefTable();
        var scalarOp = TryToScalarOp(expr);
        return scalarOp is not null ? ValueDomainAnalyzer.Analyze(scalarOp, colRefs) : null;
    }

    private static EquatableList<ScalarOp>? TryConvertArgs(IList<ScalarExpression> parameters)
    {
        var list = new List<ScalarOp>(parameters.Count);
        foreach (var p in parameters)
        {
            if (TryToScalarOp(p) is not { } converted)
            {
                return null;
            }

            list.Add(converted);
        }

        return EquatableList.From(list);
    }

    private static ScalarOp? TryToScalarOp(ScalarExpression expr)
    {
        switch (expr)
        {
            case ParenthesisExpression paren:
                return TryToScalarOp(paren.Expression);

            case StringLiteral s:
                return new ScaConst(s.Value, new SqlType(s.IsNational ? SqlTypeCategory.NVarChar : SqlTypeCategory.VarChar, Length: Math.Max(1, s.Value.Length)), false);

            case IntegerLiteral i when long.TryParse(i.Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var iv):
                return new ScaConst(iv, new SqlType(SqlTypeCategory.Int), false);

            case NumericLiteral n when decimal.TryParse(n.Value, NumberStyles.Number, CultureInfo.InvariantCulture, out var dv):
                return new ScaConst(dv, new SqlType(SqlTypeCategory.Decimal), false);

            case NullLiteral:
                return new ScaConst(null, null, true);

            case CastCall cast:
                if (TryToScalarOp(cast.Parameter) is { } castChild
                    && SqlTypeReferenceResolver.Resolve(cast.DataType, null, null, 30) is { } castTarget)
                {
                    return new ScaConvert(castChild, castTarget, IsImplicit: false);
                }

                return null;

            case ConvertCall conv:
                if (TryToScalarOp(conv.Parameter) is { } convChild
                    && SqlTypeReferenceResolver.Resolve(conv.DataType, null, null, 30) is { } convTarget)
                {
                    return new ScaConvert(convChild, convTarget, IsImplicit: false);
                }

                return null;

            case LeftFunctionCall leftFn:
                return TryConvertArgs(leftFn.Parameters) is { } leftArgs
                    ? new ScaIntrinsic("LEFT", leftArgs, true)
                    : null;

            case RightFunctionCall rightFn:
                return TryConvertArgs(rightFn.Parameters) is { } rightArgs
                    ? new ScaIntrinsic("RIGHT", rightArgs, true)
                    : null;

            case CoalesceExpression coal:
                return TryConvertArgs(coal.Expressions) is { } coalArgs
                    ? new ScaIntrinsic("COALESCE", coalArgs, false)
                    : null;

            case IIfCall iif:
                if (TryToScalarOp(iif.ThenExpression) is { } thenOp
                    && TryToScalarOp(iif.ElseExpression) is { } elseOp)
                {
                    var predPlaceholder = new ScaConst(true, new SqlType(SqlTypeCategory.Bit), false);
                    return new ScaIntrinsic("IIF", EquatableList.Of<ScalarOp>(predPlaceholder, thenOp, elseOp), false);
                }

                return null;

            case FunctionCall fn:
                return TryConvertArgs(fn.Parameters) is { } fnArgs
                    ? new ScaIntrinsic(fn.FunctionName.Value, fnArgs, false)
                    : null;

            default:
                return null;
        }
    }
}
