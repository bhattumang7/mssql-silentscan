namespace SilentScan.Core.Optimizer.Ir;

public static class VectorDimensions
{
    private const int HeaderBytes = 8;

    private const int SingleBaseType = 0;

    private const int HalfBaseType = 1;

    private const int SingleBytes = 4;

    private const int HalfBytes = 2;

    public static int Capacity(TypeInfo type)
    {
        if (type.Ordinal is null)
        {
            throw new ArgumentOutOfRangeException(nameof(type));
        }

        var baseType = SafeConversion.Scale(type);
        var bytes = SafeConversion.MaxLength(type) - HeaderBytes;
        return baseType switch
        {
            SingleBaseType => bytes / SingleBytes,
            HalfBaseType => bytes / HalfBytes,
            _ => throw new ArgumentOutOfRangeException(nameof(type)),
        };
    }
}
