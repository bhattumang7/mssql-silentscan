namespace SilentScan.Core.Optimizer.Ir;

public static class NumericResultShape
{
    private const byte MaxPrecision = 0x26;

    private const byte MinimumScale = 6;

    public static (byte Precision, byte Scale) Add(byte firstPrecision, byte firstScale, byte secondPrecision, byte secondScale)
    {
        var firstDigits = firstPrecision - firstScale;
        var secondDigits = secondPrecision - secondScale;
        var digits = unchecked((byte)(firstDigits <= secondDigits ? secondDigits : firstDigits));
        digits = digits > MaxPrecision ? MaxPrecision : digits;
        var scale = firstScale <= secondScale ? secondScale : firstScale;
        var total = unchecked((byte)(scale + 1 + digits));
        var precision = total > MaxPrecision ? MaxPrecision : total;
        if (precision - digits < scale)
        {
            scale = unchecked((byte)(precision - digits));
        }

        return (precision, scale);
    }

    public static (byte Precision, byte Scale) Multiply(byte firstPrecision, byte firstScale, byte secondPrecision, byte secondScale)
    {
        var digits = unchecked((byte)(firstPrecision - firstScale - secondScale + (byte)(secondPrecision + 1)));
        digits = digits > MaxPrecision ? MaxPrecision : digits;
        var scale = unchecked((byte)(firstScale + secondScale));
        byte minimum;
        if (scale > MaxPrecision)
        {
            scale = MaxPrecision;
            minimum = MinimumScale;
        }
        else
        {
            minimum = scale >= MinimumScale ? MinimumScale : scale;
        }

        return Reduce(digits, scale, minimum);
    }

    public static (byte Precision, byte Scale) Divide(byte firstPrecision, byte firstScale, byte secondPrecision, byte secondScale)
    {
        var digits = unchecked((byte)(firstPrecision - firstScale + secondScale));
        byte scale;
        byte minimum;
        if (firstScale + 1 + secondPrecision <= MinimumScale)
        {
            scale = MinimumScale;
            minimum = MinimumScale;
        }
        else
        {
            scale = unchecked((byte)(firstScale + 1 + secondPrecision));
            minimum = scale < MinimumScale ? scale : MinimumScale;
        }

        digits = digits > MaxPrecision ? MaxPrecision : digits;
        return Reduce(digits, scale, minimum);
    }

    public static (byte Precision, byte Scale) Modulo(byte firstPrecision, byte firstScale, byte secondPrecision, byte secondScale)
    {
        var secondDigits = unchecked((byte)(secondPrecision - secondScale));
        var firstDigits = unchecked((byte)(firstPrecision - firstScale));
        var scale = firstScale <= secondScale ? secondScale : firstScale;
        var digits = firstDigits >= secondDigits ? secondDigits : firstDigits;
        return (unchecked((byte)(digits + scale)), scale);
    }

    private static (byte Precision, byte Scale) Reduce(byte digits, byte scale, byte minimum)
    {
        var total = unchecked((byte)(digits + scale));
        var precision = total > MaxPrecision ? MaxPrecision : total;
        var spare = precision - digits;
        var reduced = unchecked((byte)(precision - digits));
        if ((uint)spare >= scale)
        {
            reduced = scale;
        }

        return (precision, reduced > minimum ? reduced : minimum);
    }
}
