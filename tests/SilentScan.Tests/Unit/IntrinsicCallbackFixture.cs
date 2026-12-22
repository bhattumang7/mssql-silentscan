using SilentScan.Core.Optimizer.Ir;

namespace SilentScan.Tests.Unit;

internal static class IntrinsicCallbackFixture
{
    public const int Latin = 0x3400d008;

    public const int Surrogate = 0x100;

    public const int VariationSelector = 0x60100;

    public static TypeInfo T(byte xvt, int length = 0, int precision = 0, int scale = 0, int flags = 0, int collation = 0, uint? dword4 = null) =>
        new(xvt, (byte)flags, (ushort)length, (byte)precision, (byte)scale, collation) { Dword4 = dword4 ?? xvt };

    public static TypeInfo Int(int flags = 0) => T(TdsTypeCode.SqlInt, 4, 10, 0, flags);

    public static TypeInfo Varchar(int length, int collation = Latin, int flags = 0) => T(TdsTypeCode.VarChar, length, 0, 0, flags, collation);

    public static TypeInfo Nvarchar(int length, int collation = Latin, int flags = 0) => T(TdsTypeCode.NVarChar, length, 0, 0, flags, collation);

    public static TypeInfo Max(byte xvt = TdsTypeCode.VarChar, int collation = Latin) => T(xvt, TypeInfo.UnlimitedLength, 0, 0, 0, collation);

    public static TypeInfo Decimal(int precision, int scale, int flags = 0) => T(TdsTypeCode.SqlDecimal, 9, precision, scale, flags);

    public static RuleOperand Argument(TypeInfo type) => new(type, 0, 0x58);

    public static RuleOperand Constant(TypeInfo type, int number = 0, byte tag = 0, string text = "", int? bytes = null) =>
        new(type, 0, ScalarClassNo.Constant, Constant: new RuleConstant(false, false, number, tag, text, bytes ?? (text.Length * 2)));

    public static RuleOperand Column(TypeInfo type, bool variable = false, bool file = false) =>
        new(type, 0, ScalarClassNo.Identifier, variable) { ColumnSupportsFileFunctions = file };

    public static RuleDerivationFake State(TypeInfo result, params TypeInfo[] operands) =>
        State(result, [.. operands.Select(Argument)], operands);

    public static RuleDerivationFake State(TypeInfo result, RuleOperand[] arguments, TypeInfo[] operands, bool raise = true, int intrinsic = 0) =>
        new(new RuleOperator(0x58, 0, intrinsic, 0), arguments) { Operands = [.. operands.Select(type => new AlgTypeInfo(type, 0, 2))], ResultType = result, Raise = raise };

    public static RuleDerivationFake State(TypeInfo result, RuleOperand[] arguments, bool raise = true) =>
        State(result, arguments, [.. arguments.Select(argument => argument.Type)], raise);

    public static bool Run(IntrinsicCallbackKind kind, RuleDerivationFake state, RuleSettings? settings = null)
    {
        if (settings is not null)
        {
            state.Settings = settings;
        }

        return state.RunCallback((int)kind, state.Operands, state.Raise);
    }

    public static int[] Numbers(RuleDerivationFake state) => [.. state.Errors.Select(error => error.Number)];
}
