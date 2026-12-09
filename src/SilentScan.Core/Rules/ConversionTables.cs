namespace SilentScan.Core.Rules;

internal static class ConversionTables
{
    internal const int Smallint = 1;
    internal const int Int = 2;
    internal const int Real = 3;
    internal const int Float = 4;
    internal const int Money = 5;
    internal const int Bit = 6;
    internal const int Tinyint = 7;
    internal const int Bigint = 8;
    internal const int UniqueIdentifier = 9;
    internal const int Decimal = 10;
    internal const int Binary = 12;
    internal const int Char = 13;
    internal const int NChar = 14;
    internal const int VarBinary = 15;
    internal const int VarChar = 16;
    internal const int NVarChar = 17;
    internal const int DateTime = 18;
    internal const int SmallDateTime = 19;
    internal const int SmallMoney = 20;
    internal const int Timestamp = 21;
    internal const int Text = 22;
    internal const int Image = 23;
    internal const int NText = 24;
    internal const int SqlVariant = 26;
    internal const int UserDefined = 27;
    internal const int Xml = 29;
    internal const int Date = 31;
    internal const int Time = 32;
    internal const int DateTime2 = 33;
    internal const int DateTimeOffset = 34;
    internal const int Json = 36;

    private const string NoTypesRow = "0000000000000000000000000000000000000";
    private const string NumericComparableRow = "0111111110110000000010000000000000000";
    private const string NumericImplicitRow = "0222222220222222222222000020000000000";

    private static readonly int[] PrecedenceByOrdinal =
        [0, 14, 15, 20, 21, 18, 12, 13, 16, 7, 19, 19, 2, 4, 6, 1, 3, 5, 25, 24, 17, 8, 10, 9, 11, 29, 28, 30, 0, 31, 31, 23, 22, 26, 27, 0, 32];

    private static readonly string[] ComparableRows =
    [
        NoTypesRow,
        NumericComparableRow,
        NumericComparableRow,
        NumericComparableRow,
        NumericComparableRow,
        NumericComparableRow,
        NumericComparableRow,
        NumericComparableRow,
        NumericComparableRow,
        "0000000001000000000000000000000000000",
        NumericComparableRow,
        NumericComparableRow,
        "0000000000001001000000000000000000000",
        "0000000000000200200000000000000000000",
        "0000000000000020020000000000000000000",
        "0000000000001001000000000000000000000",
        "0000000000000200200000000000000000000",
        "0000000000000020020000000000000000000",
        TypesWithDate,
        TypesWithDate,
        NumericComparableRow,
        "0000000000000000000001000000000000000",
        "0000000000000000000000200000000000000",
        "0000000000000000000000010000000000000",
        "0000000000000000000000002000000000000",
        NoTypesRow,
        "0000000000000000000000000010000000000",
        "0000000000000000000000000003000000000",
        NoTypesRow,
        "0000000000000000000000000000010000000",
        NoTypesRow,
        TypesWithDate,
        "0000000000000000000000000000000010000",
        TypesWithDate,
        TypesWithDate,
        NoTypesRow,
        "0000000000000000000000000000000000001",
    ];

    private static readonly string[] SafeConvertRows =
    [
        "1111111111111111111111111111000111100",
        "0111110010220000000010000000000000000",
        "0010110010220000000000000000000000000",
        "0001100000000000000000000000000000000",
        "0000100000000000000000000000000000000",
        "0000010000220000000000000000000000000",
        "0111111110220000000010000000000000000",
        "0111110110220000000010000000000000000",
        "0000000010220000000000000000000000000",
        "0000000001000000000000000000000000000",
        "0222220220220000000020000000000000000",
        "0222220220220000000020000000000000000",
        "0000000000003003000003000000000000000",
        "0000000000000440440000000000000000000",
        "0000000000000040040000000000000000000",
        "0000000000003003000003000000000000000",
        "0000000000000440440000000000000000000",
        "0000000000000040040000000000000000000",
        "0000000000000000001000000000000006600",
        "0000000000000000001100000000000001100",
        "0000010000220000000010000000000000000",
        "0000000000003003000001000000000000000",
        NoTypesRow,
        NoTypesRow,
        NoTypesRow,
        NoTypesRow,
        "0000000000000000000000000010000000000",
        "0000000000000000000000000005000000000",
        NoTypesRow,
        NoTypesRow,
        NoTypesRow,
        "0000000000000000000000000000000101100",
        "0000000000000000006600000000000066600",
        "0000000000000000000000000000000006600",
        "0000000000000000000000000000000000600",
        NoTypesRow,
        NoTypesRow,
    ];

    private static readonly string[] ImplicitConversionRows =
    [
        "2222222222222222222222222022022222202",
        NumericImplicitRow,
        NumericImplicitRow,
        "0222222220222222222220000020000000000",
        "0222222220222222222220000020000000000",
        NumericImplicitRow,
        NumericImplicitRow,
        NumericImplicitRow,
        NumericImplicitRow,
        "0000000002002222220000000020000000000",
        NumericImplicitRow,
        NumericImplicitRow,
        "0220022222222222222222020022020111100",
        "0222222222221221222221222022020222202",
        "0222222222221221222221202022020222202",
        "0220022222222222222222020022020111100",
        "0222222222221221222221222022020222202",
        "0222222222221221222221202022020222202",
        "0111111110111221222211000020000222200",
        "0111111110111221222211000020000222200",
        NumericImplicitRow,
        "0220022220222202202222020000000000000",
        "0000000000000220220000202000020000000",
        "0000000000002002000002020000000000000",
        "0000000000000220220000202000020000000",
        "0000000000000000000000000200000000000",
        "0111111111111111111110000020000111100",
        "0000000000001111110000000000020000000",
        NoTypesRow,
        "0000000000001111110000000002020000000",
        "0000000000000000000000000000002000000",
        "0000000000001221222200000020000202200",
        "0000000000001221222200000020000022200",
        "0000000000001221222200000020000222200",
        "0000000000001221222200000020000222200",
        NoTypesRow,
        "0000000000000110110000000000000000002",
    ];

    private const string StringTypes = "0000000000000100100000000000000000000";
    private const string WideStringTypes = "0000000000000010010000000000000000000";
    private const string BinaryTypes = "0000000000001001000000000000000000000";
    private const string DeepTypes = "0000000000001111110000111011011000001";
    private const string TypesWithDate = "0000000000000000001100000000000101100";
    private const string TypesWithTime = "0000000000000000001100000000000011100";
    private const string VariableTimeTypes = "0000000000000000000000000000000011100";
    private const string ExactDecimalTypes = "0000000000110000000000000000000000000";
    private const string ApproximateTypes = "0001100000000000000000000000000000000";
    private const string LargeObjectTypes = "0000000000000000000000111000010000001";
    private const string NumberTypes = "0111110110110000000010000000000000000";

    internal static int Precedence(int ordinal) => PrecedenceByOrdinal[ordinal];

    internal static int ComparableKind(int from, int to) => ComparableRows[from][to] - '0';

    internal static int SafeConvertClass(int from, int to) => SafeConvertRows[from][to] - '0';

    internal static bool IsImplicitConversion(int from, int to) => ImplicitConversionRows[from][to] == '2';

    internal static bool IsString(int ordinal) => StringTypes[ordinal] == '1';

    internal static bool IsWideString(int ordinal) => WideStringTypes[ordinal] == '1';

    internal static bool IsBinary(int ordinal) => BinaryTypes[ordinal] == '1';

    internal static bool IsDeep(int ordinal) => DeepTypes[ordinal] == '1';

    internal static bool HasDate(int ordinal) => TypesWithDate[ordinal] == '1';

    internal static bool HasTime(int ordinal) => TypesWithTime[ordinal] == '1';

    internal static bool IsVariableTime(int ordinal) => VariableTimeTypes[ordinal] == '1';

    internal static bool IsExactDecimal(int ordinal) => ExactDecimalTypes[ordinal] == '1';

    internal static bool IsApproximate(int ordinal) => ApproximateTypes[ordinal] == '1';

    internal static bool IsLargeObject(int ordinal) => LargeObjectTypes[ordinal] == '1';

    internal static bool IsNumber(int ordinal) => NumberTypes[ordinal] == '1';
}
