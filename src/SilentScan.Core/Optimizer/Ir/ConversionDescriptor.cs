namespace SilentScan.Core.Optimizer.Ir;

public readonly record struct ConversionDescriptor(TypeInfo Type, byte Marks, byte Mode, uint Trailing)
{
    private const byte KeptMarkMask = 0xf8;

    public static ConversionDescriptor FromType(TypeInfo type, byte mode, byte priorMarks) =>
        new(type, (byte)(priorMarks & KeptMarkMask), mode, 0);
}
