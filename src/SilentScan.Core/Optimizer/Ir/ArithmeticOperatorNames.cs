namespace SilentScan.Core.Optimizer.Ir;

public static class ArithmeticOperatorNames
{
    private const string Unknown = "Unknown operator";

    public static string NameOf(int kind)
    {
        if (kind > 7)
        {
            return NameOfAboveSeven(kind);
        }

        if (kind == 7)
        {
            return "'&'";
        }

        if (kind == 0)
        {
            return "add";
        }

        return NameOfOneToFive(kind);
    }

    private static string NameOfOneToFive(int kind) => kind switch
    {
        1 => "subtract",
        2 => "multiply",
        3 => "divide",
        4 => "modulo",
        5 => "minus",
        _ => Unknown,
    };

    private static string NameOfAboveSeven(int kind) => kind switch
    {
        8 => "'|'",
        9 => "'^'",
        10 => "'~'",
        11 => Unknown,
        12 => Unknown,
        13 => "concat",
        14 => "concat",
        _ => Unknown,
    };
}
