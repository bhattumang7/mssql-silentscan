namespace SilentScan.Core.Optimizer.Ir;

public sealed record ClauseExpression(BoundExpression Expression, bool Comparable, bool RefusesConstant);

public static class ClauseExpressionCheck
{
    private const byte NoCollationLabel = 3;

    private const byte ByteOrderedFlag = 8;

    private const byte EncryptedFlag = 0x10;

    private const byte UnreadableCode = 1;

    private const int Severity = 16;

    private const byte State = 1;

    public static EngineError? Check(ClauseExpression clause)
    {
        ArgumentNullException.ThrowIfNull(clause);
        var op = clause.Expression.Operator;
        if (clause.RefusesConstant && op is BoundConstant constant)
        {
            var positive = constant.Type.Xvt == TdsTypeCode.SqlInt && constant.Value.Value > 0;
            return Refused(positive ? 5308 : 5309);
        }

        return clause.Comparable && NotComparable(op.Type, op.Coercibility) is { } number ? Refused(number) : null;
    }

    public static int? NotComparable(TypeInfo type, byte coercibility)
    {
        if (type.Xvt is TdsTypeCode.Image or TdsTypeCode.Text or TdsTypeCode.NText or UnreadableCode)
        {
            return 306;
        }

        if (type.Xvt == TdsTypeCode.Xml)
        {
            return 305;
        }

        if (type.Xvt == TdsTypeCode.Json)
        {
            return 13636;
        }

        if (CastCheck.IsVector(type))
        {
            return 42213;
        }

        if (coercibility == NoCollationLabel && IsSortedByCollation(type))
        {
            return 451;
        }

        return type.Xvt == TdsTypeCode.UserDefined && (type.Flags & ByteOrderedFlag) == 0 ? 249 : null;
    }

    public static bool IsSortedByCollation(TypeInfo type) =>
        IsInlineCharacter(type.Xvt)
        || ((type.Flags & EncryptedFlag) != 0 && type.Xvt != TdsTypeCode.UserDefined && IsInlineCharacter(type.UnencryptedXvt));

    private static bool IsInlineCharacter(byte code) =>
        code is TdsTypeCode.VarChar or TdsTypeCode.SqlChar or TdsTypeCode.NVarChar or TdsTypeCode.NChar;

    private static EngineError Refused(int number) => new(number, Severity, State);
}
