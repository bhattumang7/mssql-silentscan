namespace SilentScan.Core.Optimizer.Ir;

public static class DatePartKeywords
{
    private const int Year = 0;

    private const int Quarter = 1;

    private const int Month = 2;

    private const int WeekDay = 3;

    private const int Day = 4;

    private const int DayOfYear = 5;

    private const int Hour = 6;

    private const int Minute = 7;

    private const int Second = 8;

    private const int Millisecond = 9;

    private const int Week = 10;

    private const int IsoWeek = 11;

    private const int Microsecond = 12;

    private const int Nanosecond = 13;

    private const int TimeZoneOffset = 14;

    private static readonly Dictionary<string, int> Values = new(StringComparer.OrdinalIgnoreCase)
    {
        ["year"] = Year,
        ["yyyy"] = Year,
        ["yy"] = Year,
        ["quarter"] = Quarter,
        ["qq"] = Quarter,
        ["q"] = Quarter,
        ["month"] = Month,
        ["mm"] = Month,
        ["m"] = Month,
        ["weekday"] = WeekDay,
        ["dw"] = WeekDay,
        ["w"] = WeekDay,
        ["day"] = Day,
        ["dd"] = Day,
        ["d"] = Day,
        ["dayofyear"] = DayOfYear,
        ["dy"] = DayOfYear,
        ["y"] = DayOfYear,
        ["hour"] = Hour,
        ["hh"] = Hour,
        ["minute"] = Minute,
        ["mi"] = Minute,
        ["n"] = Minute,
        ["second"] = Second,
        ["ss"] = Second,
        ["s"] = Second,
        ["millisecond"] = Millisecond,
        ["ms"] = Millisecond,
        ["week"] = Week,
        ["wk"] = Week,
        ["ww"] = Week,
        ["iso_week"] = IsoWeek,
        ["isowk"] = IsoWeek,
        ["isoww"] = IsoWeek,
        ["microsecond"] = Microsecond,
        ["mcs"] = Microsecond,
        ["nanosecond"] = Nanosecond,
        ["ns"] = Nanosecond,
        ["tzoffset"] = TimeZoneOffset,
        ["tz"] = TimeZoneOffset,
    };

    public static int? ValueOf(string keyword) => Values.TryGetValue(keyword, out var value) ? value : null;

    public static int? DatePartOfShorthand(int intrinsicId) => intrinsicId switch
    {
        0x23 => Day,
        0x44 => Year,
        0x50 => Month,
        _ => null,
    };

    public static bool TakesKeyword(int intrinsicId) => intrinsicId is 0x9a or 0x9b or 0xa6 or 0xa8 or 0xcb or 0xe1 or 0x260;
}
