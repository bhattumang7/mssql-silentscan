namespace SilentScan.Core.Optimizer.Ir;

public static class ScalarClassNo
{
    public const int Arithmetic = 0x57;

    public const int Intrinsic = 0x58;

    public const int Logical = 0x59;

    public const int Aggregate = 0x5a;

    public const int Subquery = 0x5b;

    public const int SecondSubquery = 0x5c;

    public const int Assign = 0x61;

    public const int Constant = 0x62;

    public const int Identifier = 0x63;

    public const int Comparison = 0x64;

    public const int MultiAssign = 0x6b;

    public const int TupleComparison = 0x70;

    public const int Case = 0x82;

    public const int GraphColumn = 0x87;
}
