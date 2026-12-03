namespace SilentScan.Core.Predicates;

public static class PartitionEliminationDetail
{
    public const string ImplicitConversionPrefix = "implicit conversion of the partitioning column to ";

    public static bool IsImplicitConversion(string? detail) =>
        detail is not null && detail.StartsWith(ImplicitConversionPrefix, StringComparison.Ordinal);
}
