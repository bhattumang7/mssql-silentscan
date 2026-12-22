namespace SilentScan.Core.Optimizer.Ir;

public static class OperatorDisplayNames
{
    private const string Unknown = "Unknown operator";

    public static string Of(int classNo, int kind)
    {
        if (classNo == ScalarClassNo.Arithmetic)
        {
            return ArithmeticOperatorNames.NameOf(kind);
        }

        if (classNo == ScalarClassNo.Comparison)
        {
            return Comparison(kind);
        }

        if (classNo == ScalarClassNo.Logical)
        {
            return Logical(kind);
        }

        return classNo == ScalarClassNo.Constant ? "constant" : Unknown;
    }

    private static string Comparison(int kind) => kind switch
    {
        1 => "less than",
        2 => "equal to",
        3 => "less than or equal to",
        4 => "greater than",
        5 => "not equal to",
        6 => "greater than or equal to",
        0x25 => "is not",
        0x42 => "is",
        0xc0 => "binary is",
        _ => Unknown,
    };

    private static string Logical(int kind) => kind switch
    {
        0 => "logical AND",
        2 => "logical OR",
        5 => "not",
        _ => Unknown,
    };
}
