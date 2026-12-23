using SilentScan.Core.TypeInference;

namespace SilentScan.Core.Optimizer.Ir;

public sealed record GroupByAggregate(string Name, ScalarOp? Argument, bool IsDistinct, SqlType? ResultType)
{
    private const string CountBig = "COUNT_BIG";
    private const string Accumulate = "ACCUM";
    private const string AccumulateSquare = "ACCUM_SQUARE";

    public int SimpleAggCount => Name switch
    {
        "SUM" or "AVG" => 2,
        "VAR" or "VARP" or "STDEV" or "STDEVP" => 3,
        _ => 1,
    };

    public static string AccumulateName => Accumulate;

    public bool SupportsBatch => Name is not ("VAR" or "VARP" or "STDEV" or "STDEVP");

    public bool IsExpanded => Name is "AVG" or "VAR" or "VARP" or "STDEV" or "STDEVP"
        || (IsDistinct && Name is not ("MIN" or "MAX"));

    public bool HasLocalStep => Name is not "CHECKSUM_AGG";

    public IEnumerable<GroupByAggregate> SimpleAggregates()
    {
        var count = new GroupByAggregate(CountBig, Argument, IsDistinct, new SqlType(SqlTypeCategory.BigInt));
        return Name switch
        {
            "COUNT" => [count],
            "SUM" or "AVG" => [count, this with { Name = Accumulate }],
            "VAR" or "VARP" or "STDEV" or "STDEVP" => [count, this with { Name = Accumulate }, this with { Name = AccumulateSquare }],
            _ => [this],
        };
    }
}
