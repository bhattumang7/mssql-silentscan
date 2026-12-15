using SilentScan.Core.Catalog;
using SilentScan.Core.Optimizer.Cardinality;

namespace SilentScan.Core.Optimizer.Engine.Cardinality;

public readonly record struct SemiJoinExposedStats(ColRefStatInfo ExposedInfo, double ExposedBaseRows, double ExposedFilteredRows);

public readonly record struct SemiJoinOtherStats(ColRefStatInfo OtherInfo, double OtherBaseRows, double OtherFilteredRows);

public readonly record struct JoinSideStats(ColRefStatInfo LeftInfo, double LeftBaseRows, double LeftFilteredRows);

public readonly record struct JoinOtherSideStats(ColRefStatInfo RightInfo, double RightBaseRows, double RightFilteredRows);

public static class EngineJoinHistogramAligner
{
    public static double EstimateEquiJoinSelectivity(
        JoinSideStats left,
        JoinOtherSideStats right,
        CardinalityModelOptions options,
        bool isNullSafeEqual = false)
    {
        var (leftInfo, leftBaseRows, leftFilteredRows) = left;
        var (rightInfo, rightBaseRows, rightFilteredRows) = right;

        ArgumentNullException.ThrowIfNull(leftInfo);
        ArgumentNullException.ThrowIfNull(rightInfo);
        ArgumentNullException.ThrowIfNull(options);

        if (leftInfo.LeadingStats is not { HistogramSteps.Count: > 0 } lStat
            || rightInfo.LeadingStats is not { HistogramSteps.Count: > 0 } rStat)
        {
            var maxD = Math.Max(1.0, Math.Max(leftInfo.DistinctCount, rightInfo.DistinctCount));
            return CardinalityConstants.ClampSelectivity(1.0 / maxD);
        }

        var (leftInput, rightInput) = BuildJoinInputs(leftInfo, leftBaseRows, leftFilteredRows, rightInfo, rightBaseRows, rightFilteredRows);
        return JoinCardinalityEstimator.EstimateHistogramEquijoinSelectivity(
            leftInput, rightInput, lStat, rStat, options.AssumeJoinPredicateDependsOnFilters, options, isNullSafeEqual);
    }

    public static double EstimateSemiJoinSelectivity(
        SemiJoinExposedStats exposed,
        SemiJoinOtherStats other,
        CardinalityModelOptions options,
        bool isNullSafeEqual = false,
        bool isAnti = false)
    {
        var (exposedInfo, exposedBaseRows, exposedFilteredRows) = exposed;
        var (otherInfo, otherBaseRows, otherFilteredRows) = other;

        ArgumentNullException.ThrowIfNull(exposedInfo);
        ArgumentNullException.ThrowIfNull(otherInfo);
        ArgumentNullException.ThrowIfNull(options);

        if (exposedInfo.LeadingStats is not { HistogramSteps.Count: > 0 } eStat
            || otherInfo.LeadingStats is not { HistogramSteps.Count: > 0 } oStat)
        {
            var dExposed = Math.Max(1.0, exposedInfo.DistinctCount);
            return CardinalityConstants.ClampSelectivity(Math.Min(dExposed, Math.Max(1.0, otherInfo.DistinctCount)) / dExposed);
        }

        var (exposedInput, otherInput) = BuildJoinInputs(exposedInfo, exposedBaseRows, exposedFilteredRows, otherInfo, otherBaseRows, otherFilteredRows);
        return JoinCardinalityEstimator.EstimateHistogramSemiJoinSelectivity(
            exposedInput, otherInput, eStat, oStat, options.AssumeJoinPredicateDependsOnFilters, options, isNullSafeEqual, isAnti);
    }

    private static (JoinInput Left, JoinInput Right) BuildJoinInputs(
        ColRefStatInfo leftInfo,
        double leftBaseRows,
        double leftFilteredRows,
        ColRefStatInfo rightInfo,
        double rightBaseRows,
        double rightFilteredRows)
    {
        var safeLeftBase = Math.Max(1.0, leftBaseRows);
        var safeRightBase = Math.Max(1.0, rightBaseRows);
        var leftTable = leftInfo.SourceTable ?? new CatalogTable("dbo", leftInfo.ColumnName ?? "Left", CatalogTableKind.Table, [], [], "ce.sql", 0, RowCount: (long)safeLeftBase);
        var rightTable = rightInfo.SourceTable ?? new CatalogTable("dbo", rightInfo.ColumnName ?? "Right", CatalogTableKind.Table, [], [], "ce.sql", 0, RowCount: (long)safeRightBase);
        return (
            new JoinInput(leftTable, safeLeftBase, Math.Max(0.0, leftFilteredRows)),
            new JoinInput(rightTable, safeRightBase, Math.Max(0.0, rightFilteredRows)));
    }
}
