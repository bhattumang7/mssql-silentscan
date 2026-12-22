namespace SilentScan.Core.Optimizer.Ir;

public static class AggregateKinds
{
    public const int Min = 0;

    public const int Max = 2;

    public const int Count = 4;

    public const int Sum = 6;

    public const int Average = 10;

    public const int Product = 12;

    public const int LastValue = 14;

    public const int FirstValue = 16;

    public const int Lag = 21;

    public const int Lead = 23;

    public const int PercentileDiscrete = 19;

    public const int PercentileContinuous = 20;

    public const int JsonArrayAggregate = 62;

    public const int JsonObjectAggregate = 63;

    public const int StandardDeviation = 25;

    public const int StandardDeviationPopulation = 26;

    public const int Variance = 27;

    public const int VariancePopulation = 28;

    public const int StatisticsBuild = 31;

    public const int ChecksumAggregate = 33;

    public const int CountBig = 36;

    public const int StringAggregate = 43;

    public const int ApproximateCountDistinct = 46;

    public const int StreamingStatisticsBuild = 55;

    public const int ApproximatePercentileContinuous = 60;

    public const int ApproximatePercentileDiscrete = 61;

    public static int? Of(string name) => name.ToUpperInvariant() switch
    {
        "MIN" => Min,
        "MAX" => Max,
        "COUNT" => Count,
        "COUNT_BIG" => CountBig,
        "SUM" => Sum,
        "AVG" => Average,
        "PRODUCT" => Product,
        "STDEV" => StandardDeviation,
        "STDEVP" => StandardDeviationPopulation,
        "VAR" => Variance,
        "VARP" => VariancePopulation,
        "CHECKSUM_AGG" => ChecksumAggregate,
        "STRING_AGG" => StringAggregate,
        "APPROX_COUNT_DISTINCT" => ApproximateCountDistinct,
        "APPROX_PERCENTILE_CONT" => ApproximatePercentileContinuous,
        "APPROX_PERCENTILE_DISC" => ApproximatePercentileDiscrete,
        "PERCENTILE_CONT" => PercentileContinuous,
        "PERCENTILE_DISC" => PercentileDiscrete,
        "LAG" => Lag,
        "LEAD" => Lead,
        "FIRST_VALUE" => FirstValue,
        "LAST_VALUE" => LastValue,
        "JSON_ARRAYAGG" => JsonArrayAggregate,
        "JSON_OBJECTAGG" => JsonObjectAggregate,
        _ => null,
    };

    public static (int First, int Count) RulesOf(int kind, int expectedArguments) => kind switch
    {
        Min or Max => (0x7a, 0x18),
        Count => (0x146, 1),
        Sum or Average => (0xc0, 5),
        Product => (0xc5, 5),
        >= 13 and <= 17 => (0x94, 1),
        19 => (0x93, 1),
        20 => (0x92, 1),
        >= 21 and <= 24 => (0x95, 3),
        >= 25 and <= 28 => (0xdb, 1),
        30 => (0x15d, 1),
        ChecksumAggregate => (0xcc, 1),
        35 => (0xcd, 1),
        CountBig => (0x9f, 1),
        StringAggregate => (0xce, 2),
        44 => (0x149, 1),
        45 => (0x148, 1),
        ApproximateCountDistinct => (0x147, 1),
        47 => (0x14a, 1),
        48 => (0x14b, 1),
        49 => (0x14c, 1),
        50 => (0x14d, 1),
        51 => (0x14e, 1),
        52 => (0x14f, 1),
        53 => (0x150, 1),
        54 => (0x151, 1),
        56 => (0x421, 1),
        58 => (0x156, 1),
        59 => (0x157, 1),
        ApproximatePercentileContinuous => (0x152, 2),
        ApproximatePercentileDiscrete => (0x154, 2),
        62 or 67 => (0x430, 1),
        63 => (0x43e, 1),
        64 => (0x471, 1),
        65 => (0x472, 1),
        66 => (0x473, 1),
        68 => (0x435, 1),
        69 => (0x436, 1),
        70 => (0x437, 1),
        71 => (0xd0, 1),
        72 => (0x474, 1),
        73 => (0x475, 1),
        _ => (0, expectedArguments),
    };
}
