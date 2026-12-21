namespace SilentScan.Core.Optimizer.Ir;

public static class DecimalStorageLength
{
    private static readonly byte[] LengthByPrecision =
    [
        0,
        5, 5, 5, 5, 5, 5, 5, 5, 5,
        9, 9, 9, 9, 9, 9, 9, 9, 9, 9,
        13, 13, 13, 13, 13, 13, 13, 13, 13,
        17, 17, 17, 17, 17, 17, 17, 17, 17, 17,
    ];

    public static int OfPrecision(int precision) =>
        precision >= 0 && precision < LengthByPrecision.Length ? LengthByPrecision[precision] : 0;
}
