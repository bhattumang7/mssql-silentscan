namespace SilentScan.Core.Optimizer.Ir;

public sealed class ScalarTypeNames : TypeDisplayName
{
    private ScalarTypeNames()
    {
    }

    public static ScalarTypeNames Instance { get; } = new();

    protected override string NameOfFlaggedType(TypeInfo type, int capacity) =>
        throw new NotSupportedException("display name of an encrypted type");

    protected override string NameFromTypeProvider(ushort word2, uint dword4, int capacity, bool appendSize, bool fourth, bool fifth) =>
        throw new NotSupportedException("display name of a user-defined type");
}
