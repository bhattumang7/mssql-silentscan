namespace SilentScan.Core.Optimizer.Ir;

public readonly record struct UdtBinaryDerivation(bool Succeeded, int ErrorNumber, bool ResetsCoercibility);

public abstract class UdtBinaryTypeDerivation
{
    public const int OperandTypeNotSupported = 403;

    protected abstract bool CheckUdtOperator(TypeInfo udtType, TypeInfo otherType);

    protected abstract bool TryCastOperand(int index, AlgTypeInfo target, bool raise);

    public UdtBinaryDerivation Derive(TypeInfo first, TypeInfo second, bool raise)
    {
        var firstIsUdt = first.Xvt == TdsTypeCode.UserDefined;
        var udt = firstIsUdt ? first : second;
        var other = firstIsUdt ? second : first;
        if (!CheckUdtOperator(udt, other))
        {
            return raise ? new UdtBinaryDerivation(true, OperandTypeNotSupported, true) : new UdtBinaryDerivation(false, 0, false);
        }

        var target = new AlgTypeInfo(udt, 0, 0);
        var index = firstIsUdt ? 1 : 0;
        return TryCastOperand(index, target, raise)
            ? new UdtBinaryDerivation(true, 0, true)
            : new UdtBinaryDerivation(false, 0, false);
    }
}
