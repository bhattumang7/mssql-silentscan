namespace SilentScan.Core.Optimizer.Ir;

public static class ByteStringHash
{
    private const int SeedFactor = 0x238f13af;

    private const int FinalFactor = 0x3e39b195;

    private const int FinalOffset = 0x3039;

    private const int ShiftStep = 5;

    private const int ShiftModulus = 24;

    public static int Of(byte[]? bytes, int length)
    {
        unchecked
        {
            var hash = length * SeedFactor;
            if (bytes is not null && length > 0)
            {
                ArgumentOutOfRangeException.ThrowIfGreaterThan(length, bytes.Length);
                var position = 0;
                for (var index = 0; index < length; index++)
                {
                    hash += (sbyte)bytes[index] << (position % ShiftModulus);
                    position += ShiftStep;
                }
            }

            return (FinalOffset - (hash * FinalFactor)) & int.MaxValue;
        }
    }
}
