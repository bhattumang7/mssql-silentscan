namespace SilentScan.Core.Optimizer.Ir;

public static class TypeComparabilityCheck
{
    public const int LargeObjectNotComparable = 306;

    public const int XmlNotComparable = 305;

    public const int JsonNotComparable = 13636;

    public const int CollationConflictError = 451;

    private const int ErrorSeverity = 16;

    private const byte ImageCode = 0x22;

    private const byte TextCode = 0x23;

    private const byte NTextCode = 0x63;

    private const byte UntypedSystemCode = 1;

    private const byte XmlCode = 0xf1;

    private const byte JsonCode = 0xf4;

    private const byte VarBinaryCode = 0xa5;

    private const int VectorLengthMark = 0xff;

    private const byte UserTypeCode = 0xf0;

    private const byte ConflictCoercibility = 3;

    public static bool IsCharacter(TypeInfo type) =>
        type.Xvt is TextCode or NTextCode or TdsTypeCode.SqlChar or TdsTypeCode.VarChar or TdsTypeCode.NChar or TdsTypeCode.NVarChar;

    public static void Check(TypeInfo type, byte coercibility, string name, uint line, IEngineErrorSink errors)
    {
        ArgumentNullException.ThrowIfNull(errors);
        if (type.Xvt is ImageCode or TextCode or NTextCode or UntypedSystemCode)
        {
            Raise(errors, LargeObjectNotComparable, line, name);
        }

        if (type.Xvt == XmlCode)
        {
            Raise(errors, XmlNotComparable, line, name);
        }

        if (type.Xvt == JsonCode)
        {
            Raise(errors, JsonNotComparable, line, name);
        }

        if (type.Xvt == VarBinaryCode && type.Length == VectorLengthMark)
        {
            throw new NotSupportedException("CheckIsTypeComparable: vector");
        }

        if (IsCharacter(type) && coercibility == ConflictCoercibility)
        {
            Raise(errors, CollationConflictError, line, name);
        }

        if (type.Xvt == UserTypeCode)
        {
            throw new NotSupportedException("CheckIsTypeComparable: user-defined type");
        }
    }

    private static void Raise(IEngineErrorSink errors, int number, uint line, string name) =>
        errors.Report(new EngineError(number, ErrorSeverity, 1, name) { Line = line });
}
