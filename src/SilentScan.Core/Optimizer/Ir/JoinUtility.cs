using SilentScan.Core.Optimizer.Cardinality;

namespace SilentScan.Core.Optimizer.Ir;

public static class JoinUtility
{
    public const int Inner = 1;

    public const int LeftSemi = 2;

    public const int RightSemi = 3;

    public const int LeftAntiSemi = 4;

    public const int RightAntiSemi = 5;

    public const int LeftOuter = 6;

    public const int RightOuter = 7;

    public const int FullOuter = 8;

    public const int NoClassNo = -1;

    public static int TypeOf(JoinKind kind) => kind switch
    {
        JoinKind.Inner => Inner,
        JoinKind.LeftSemi => LeftSemi,
        JoinKind.RightSemi => RightSemi,
        JoinKind.LeftAntiSemi => LeftAntiSemi,
        JoinKind.RightAntiSemi => RightAntiSemi,
        JoinKind.LeftOuter => LeftOuter,
        JoinKind.RightOuter => RightOuter,
        JoinKind.FullOuter => FullOuter,
        _ => throw new ArgumentOutOfRangeException(nameof(kind)),
    };

    public static bool SideExposed(int joinType, bool firstSide) => joinType switch
    {
        Inner or LeftOuter or RightOuter or FullOuter => true,
        LeftSemi or LeftAntiSemi => firstSide,
        RightSemi or RightAntiSemi => !firstSide,
        _ => false,
    };

    public static bool SideExposedByIndex(int joinType, uint side) => SideExposed(joinType, side == 0);

    public static bool SidePreserved(int joinType, bool firstSide) => joinType switch
    {
        LeftOuter => firstSide,
        RightOuter => !firstSide,
        FullOuter => true,
        _ => false,
    };

    public static bool SidePreservedByIndex(int joinType, uint side) => SidePreserved(joinType, side == 0);

    public static bool SemiJoin(int joinType) => joinType is LeftSemi or RightSemi;

    public static bool AntiSemiJoin(int joinType) => joinType is LeftAntiSemi or RightAntiSemi;

    public static bool OuterJoin(int joinType) => joinType is LeftOuter or RightOuter or FullOuter;

    public static bool FilteringJoin(int joinType) => joinType is LeftSemi or RightSemi or LeftAntiSemi or RightAntiSemi;

    public static int ClassNoOf(int joinType) => joinType switch
    {
        Inner => 0x0e,
        LeftSemi => 0x13,
        RightSemi => 0x14,
        LeftAntiSemi => 0x15,
        RightAntiSemi => 0x16,
        LeftOuter => 0x11,
        RightOuter => 0x12,
        FullOuter => 0x10,
        _ => NoClassNo,
    };
}
