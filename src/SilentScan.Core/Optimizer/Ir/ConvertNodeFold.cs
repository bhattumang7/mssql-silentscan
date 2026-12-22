namespace SilentScan.Core.Optimizer.Ir;

public interface IConvertFoldEnvironment : IConstantFoldEnvironment
{
    StatementErrorState CurrentStatementErrors { get; }

    bool ContextKeepsVariantConstants { get; }

    bool IsNativelyCompiled(QueryBindState query);
}

public static class ConvertNodeFold
{
    public const int Utf8NativeProcedureError = 12356;

    private const byte NotNullFlag = 0x01;

    private const int Utf8CollationBit = 0x80;

    public static BoundExpression Fold(ConvertOperator convert, BoundExpression expr, QueryBindState? query, IConvertFoldEnvironment environment, bool alternateLargeValueStore = false, bool evaluateAnyway = false)
    {
        ArgumentNullException.ThrowIfNull(convert);
        ArgumentNullException.ThrowIfNull(expr);
        ArgumentNullException.ThrowIfNull(environment);
        var target = convert.Type;
        if (environment.CurrentStatementErrors.HadError
            && (target.Xvt == TdsTypeCode.UserDefined || expr.Operator.Type.Xvt == TdsTypeCode.UserDefined))
        {
            return expr;
        }

        if (expr.Children.Length == 1
            && target.Xvt != TdsTypeCode.SqlVariant
            && expr.Children[0]!.Operator is ConstantOperator { ConstantTypeByte: TdsTypeCode.SqlVariant }
            && environment.ContextKeepsVariantConstants)
        {
            return expr;
        }

        if (query is not null
            && environment.IsNativelyCompiled(query)
            && EncryptionTypeChange.IsNonUnicode(target.Xvt)
            && (target.CollationWord & Utf8CollationBit) != 0)
        {
            environment.Report(new EngineError(Utf8NativeProcedureError));
        }

        var folded = ConstantFold.Fold(convert, expr, query, environment, alternateLargeValueStore, evaluateAnyway);
        if (convert.MarksFoldedConstantNotNull && folded.Operator is ConstantOperator constant)
        {
            constant.SetType(constant.Type with { Flags = (byte)(constant.Type.Flags | NotNullFlag) });
        }

        return folded;
    }
}
