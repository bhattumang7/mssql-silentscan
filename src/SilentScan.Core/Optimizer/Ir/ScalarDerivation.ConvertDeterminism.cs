namespace SilentScan.Core.Optimizer.Ir;

public sealed partial class ScalarDerivation
{
    private const int FirstDeterministicStyle = 20;

    private const int LastDeterministicShortStyle = 21;

    private const int FirstCenturyStyle = 100;

    public void CheckConversionDeterminism(byte source, byte target, int style)
    {
        var languageDependent = (IsCharacterCode(source) && IsDateTimeCode(target)) || (IsDateTimeCode(source) && IsCharacterCode(target));
        if (languageDependent)
        {
            if (!IsDeterministicStyle(style))
            {
                Query.SetNonDeterministic(BoundClassCode.Convert);
            }
        }

        if (source == TdsTypeCode.SqlVariant)
        {
            Query.SetNonDeterministic(BoundClassCode.Convert);
        }

        if (IsImpreciseCode(source) || IsImpreciseCode(target))
        {
            Query.SetImprecise(BoundClassCode.Convert);
        }
    }

    public void CheckArithmeticDeterminism(BoundOperator arithmetic)
    {
        ArgumentNullException.ThrowIfNull(arithmetic);
        if (IsImpreciseCode(arithmetic.Type.Xvt))
        {
            Query.SetImprecise(arithmetic.ClassNo);
        }
    }

    private static bool IsDeterministicStyle(int style) =>
        style is >= FirstDeterministicStyle and <= LastDeterministicShortStyle
        || (style >= FirstCenturyStyle && style is not (100 or 106 or 107 or 109 or 113));

    private static bool IsImpreciseCode(byte code) => code is TdsTypeCode.Real or TdsTypeCode.SqlFloat;

    private static bool IsCharacterCode(byte code) =>
        code is TdsTypeCode.VarChar or TdsTypeCode.SqlChar or TdsTypeCode.NVarChar or TdsTypeCode.NChar;

    private static bool IsDateTimeCode(byte code) =>
        code is TdsTypeCode.Date or TdsTypeCode.Time or TdsTypeCode.DateTime2 or TdsTypeCode.DateTimeOffset
            or TdsTypeCode.SmallDateTime or TdsTypeCode.DateTime;
}
