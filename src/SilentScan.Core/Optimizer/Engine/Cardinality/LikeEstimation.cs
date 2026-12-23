using SilentScan.Core.Catalog;
using SilentScan.Core.Common;
using SilentScan.Core.Optimizer.Cardinality;
using SilentScan.Core.Optimizer.Ir;
using SilentScan.Core.TypeInference;
using System.Text;

namespace SilentScan.Core.Optimizer.Engine.Cardinality;

internal static class LikeEstimation
{
    private static readonly char[] WildcardStarts = ['%', '_', '['];

    public readonly record struct Predicate(string Pattern, bool IsNot, ScalarOp? Escape);

    public readonly record struct Column(SqlType? Type, double NullFraction, double TableRows, double? UniqueKeyRows)
    {
        public bool HasSummary { get; init; } = true;
    }

    public static double Negate(double selectivity, bool isNot, double nullFraction) =>
        isNot ? CardinalityConstants.ClampSelectivity(1.0 - selectivity - nullFraction) : selectivity;

    public static double Estimate(
        Predicate predicate,
        CatalogStatisticsInfo? statistics,
        Column column,
        CardinalityModelOptions options,
        Func<string, double> equality)
    {
        var (columnType, nullFraction, _, uniqueKeyRows) = column;
        var hasSummary = column.HasSummary;
        var pattern = predicate.Pattern;
        var escape = EscapeCharacter(predicate.Escape);
        var legacy = options.Estimator != CardinalityEstimator.New;
        if (FirstWildcard(pattern, escape) < 0)
        {
            if (legacy && uniqueKeyRows is { } rows)
            {
                return Negate(rows > 1.0 ? 1.0 / rows : 1.0, predicate.IsNot, nullFraction);
            }

            return legacy && hasSummary && statistics is not null && SummaryNotUsedReason(predicate, statistics, columnType, escape, out var exact) is null
                ? exact
                : Negate(equality(Unescape(pattern, escape)), predicate.IsNot, nullFraction);
        }

        if (escape is null && pattern.All(static character => character == '%'))
        {
            return Negate(CardinalityConstants.ClampSelectivity(1.0 - nullFraction), predicate.IsNot, nullFraction);
        }

        if (statistics is null)
        {
            return Negate(GuessWithoutStatistics(pattern), predicate.IsNot, nullFraction);
        }

        var probability = 0.0;
        var summaryState = hasSummary
            ? SummaryNotUsedReason(predicate, statistics, columnType, escape, out probability)
            : "the histogram has no string summary";
        if (summaryState is null)
        {
            return probability;
        }

        if (legacy)
        {
            return Negate(LegacySelectivity(pattern, escape, statistics, column, options, summaryState), predicate.IsNot, nullFraction);
        }

        return Negate(IntervalSelectivity(pattern, escape, statistics, column, options, summaryState), predicate.IsNot, nullFraction);
    }

    private static double IntervalSelectivity(
        string pattern,
        char? escape,
        CatalogStatisticsInfo statistics,
        Column column,
        CardinalityModelOptions options,
        string summaryState)
    {
        double interval;
        if (column.Type is { } type && EngineSqlSortOrder.WideBinarySortIdOf(type) is { } wideId)
        {
            var wide = LikeRangeBounds.ComputeWide(pattern, escape, wideId);
            if (wide.Low is null && wide.High is null)
            {
                return CardinalityConstants.SelectivityLike;
            }

            interval = EngineHistogramCalculator.EvaluateWideInterval(statistics, wide, wideId, column.TableRows, options, type);
        }
        else
        {
            if (!TryBounds(pattern, escape, column.Type, out var bounds, out _))
            {
                return HasNoLiteralPrefix(pattern, escape)
                    ? CardinalityConstants.SelectivityLike
                    : throw BoundsNotComputed(summaryState);
            }

            if (bounds.Low is null && bounds.High is null)
            {
                return CardinalityConstants.SelectivityLike;
            }

            interval = EngineHistogramCalculator.EvaluateByteInterval(statistics, bounds, column.TableRows, options, column.Type!);
        }

        var position = FirstWildcard(pattern, escape);
        return position > 0 && position == pattern.Length - 1 && pattern[position] == '%'
            ? interval
            : CardinalityConstants.ClampSelectivity(interval * CardinalityConstants.SelectivityLike);
    }

    private static double LegacySelectivity(
        string pattern,
        char? escape,
        CatalogStatisticsInfo statistics,
        Column column,
        CardinalityModelOptions options,
        string summaryState)
    {
        var position = FirstWildcard(pattern, escape);
        var inner = position < pattern.Length - 1 || pattern[position] is '[' or '_';
        var fixesOrLevel130 = options.QueryOptimizerHotfixesEnabled || options.EffectiveCompatibilityLevel >= 130;
        if (HasNoLiteralPrefix(pattern, escape) || (!fixesOrLevel130 && inner))
        {
            return LegacyGuess(pattern, escape, column.Type, statistics);
        }

        if (!TryBounds(pattern, escape, column.Type, out var bounds, out var sortId))
        {
            throw BoundsNotComputed(summaryState);
        }

        if (bounds.Low is null || bounds.High is null)
        {
            return LegacyGuess(pattern, escape, column.Type, statistics);
        }

        if (column.Type is not { IsMax: false, Length: { } length })
        {
            throw BoundsNotComputed(summaryState);
        }

        var filtered = LikeLegacyRangeFilter.Selectivity(statistics, bounds, sortId, length, column.TableRows);
        return fixesOrLevel130 && inner
            ? CardinalityConstants.ClampSelectivity(filtered * CardinalityConstants.SelectivityLike)
            : filtered;
    }

    private static bool TryBounds(string pattern, char? escape, SqlType? columnType, out LikeRangeBounds.Bounds bounds, out int sortId)
    {
        bounds = default;
        sortId = 0;
        if (columnType is not { Category: SqlTypeCategory.Char or SqlTypeCategory.VarChar }
            || EngineSqlSortOrder.SortKeyIdOf(columnType.Collation) is not { } id)
        {
            return false;
        }

        sortId = id;
        return LikeRangeBounds.TryCompute(pattern, escape, id, out bounds);
    }

    private static bool HasNoLiteralPrefix(string pattern, char? escape) =>
        FirstWildcard(pattern, escape) == 0 && pattern[0] != '[';

    private static UnmodeledEstimateException BoundsNotComputed(string summaryState) =>
        new($"The pattern is estimated from the histogram over its LikeRangeStart and LikeRangeEnd bounds because {summaryState}, and those bounds are not computed for this column type, collation or pattern.");

    private static string? SummaryNotUsedReason(
        Predicate predicate,
        CatalogStatisticsInfo statistics,
        SqlType? columnType,
        char? escape,
        out double probability)
    {
        probability = 0.0;
        if (escape is not null)
        {
            return "the statement has an ESCAPE clause";
        }

        if (!EngineStringSummary.UsesSummary(columnType))
        {
            return "the column type has no string summary";
        }

        if (statistics.StatsStreamRaw is not { } stream)
        {
            throw new UnmodeledEstimateException("The statistics stream that holds the string summary of the column was not read.");
        }

        if (EngineStringSummary.HasNoSummary(stream))
        {
            return "the statistics have no string summary";
        }

        if (statistics.FilterDefinition is not null || !EngineStringSummary.IsSupportedColumn(columnType, out var sortId))
        {
            throw new UnmodeledEstimateException("The pattern is estimated from the string summary, and the sort weights of the column's collation are not available.");
        }

        if (EngineStringSummary.TryParse(stream, columnType) is not { } summary)
        {
            throw new UnmodeledEstimateException("The pattern is estimated from the string summary, and the format of the column's statistics stream was not recognized.");
        }

        var pattern = predicate.Pattern;
        if (pattern.Contains('[') && !pattern.Contains('%') && !pattern.Contains('_') && HasOnlySingleMemberSets(pattern))
        {
            throw new UnmodeledEstimateException("A pattern whose sets hold one character each is estimated as an equality, which is not modelled.");
        }

        if (!summary.TryProbability(pattern, predicate.IsNot, sortId, out var found))
        {
            return "the string summary cannot answer the pattern";
        }

        probability = CardinalityConstants.ClampSelectivity(found);
        return null;
    }

    private static int FirstWildcard(string pattern, char? escape)
    {
        for (var i = 0; i < pattern.Length; i++)
        {
            if (pattern[i] == escape)
            {
                i++;
            }
            else if (pattern[i] is '%' or '_' or '[')
            {
                return i;
            }
        }

        return -1;
    }

    private static (int Length, int Degree) ConstantLengthAndDegree(string pattern, char? escape)
    {
        var length = 0;
        var degree = 0;
        var percentRun = false;
        for (var i = 0; i < pattern.Length;)
        {
            var escaped = pattern[i] == escape && i + 1 < pattern.Length;
            if (escaped)
            {
                i++;
            }

            if (!escaped && pattern[i] == '%')
            {
                degree += percentRun ? 0 : 1;
                percentRun = true;
            }
            else if (escaped || pattern[i] is not ('_' or '['))
            {
                length++;
                percentRun = false;
            }

            i++;
        }

        return (length, degree);
    }

    private static double LegacyGuess(string pattern, char? escape, SqlType? columnType, CatalogStatisticsInfo statistics)
    {
        if (columnType is null
            || columnType.Category is not (SqlTypeCategory.Char or SqlTypeCategory.VarChar or SqlTypeCategory.NChar or SqlTypeCategory.NVarChar)
            || (!columnType.IsMax && columnType.Length is null))
        {
            throw new UnmodeledEstimateException("The legacy estimator's LIKE guess needs the maximum length of a character column.");
        }

        if (pattern.Any(static character => !char.IsAscii(character)))
        {
            throw new UnmodeledEstimateException("The legacy estimator's LIKE guess counts the bytes of the pattern, which is not modelled for non-ASCII characters.");
        }

        var declared = columnType.IsMax ? ushort.MaxValue : columnType.Length!.Value;
        var maximum = columnType.Category == SqlTypeCategory.NVarChar && !columnType.IsMax ? declared * 2 : declared;
        var average = AverageLength(columnType, statistics, maximum);
        var (length, degree) = ConstantLengthAndDegree(pattern, escape);
        if (length == 0)
        {
            return degree > 0 ? 1.0 : CardinalityConstants.SelectivityLike;
        }

        if (length > maximum)
        {
            return 0.0;
        }

        var lengthFactor = Math.Max(1.0, Math.Log(average));
        return Math.Clamp(lengthFactor * (Math.Max(degree, 1) * (CardinalityConstants.SelectivityLike / length)), 0.0, 1.0);
    }

    private static int AverageLength(SqlType columnType, CatalogStatisticsInfo statistics, int maximum)
    {
        var average = maximum;
        if (columnType.IsMax || columnType.Category is SqlTypeCategory.VarChar or SqlTypeCategory.NVarChar)
        {
            average = statistics.DensityVector is [var leading, ..]
                ? (int)(float)leading.AverageLength
                : throw new UnmodeledEstimateException("The legacy estimator's LIKE guess needs the average column length of the statistics density vector, which was not read.");
        }

        return average == 0 ? maximum / 2 : average;
    }

    private static double GuessWithoutStatistics(string pattern)
    {
        var wildcard = pattern.IndexOfAny(WildcardStarts);
        if (wildcard <= 0)
        {
            return CardinalityConstants.SelectivityLike;
        }

        var interval = CardinalityConstants.SelectivityGreaterThan * CardinalityConstants.SelectivityGreaterThan;
        return wildcard < pattern.Length - 1 || pattern[wildcard] != '%'
            ? CardinalityConstants.ClampSelectivity(interval * CardinalityConstants.SelectivityLike)
            : interval;
    }

    private static char? EscapeCharacter(ScalarOp? escape) => escape switch
    {
        null => null,
        ScaConst { Value: string { Length: 1 } text } => text[0],
        _ => throw new UnmodeledEstimateException("A LIKE predicate whose ESCAPE is not a one-character literal is not modelled."),
    };

    private static string Unescape(string pattern, char? escape)
    {
        if (escape is null)
        {
            return pattern;
        }

        var literal = new StringBuilder(pattern.Length);
        for (var i = 0; i < pattern.Length; i++)
        {
            if (pattern[i] == escape && i + 1 < pattern.Length)
            {
                i++;
            }

            literal.Append(pattern[i]);
        }

        return literal.ToString();
    }

    private static bool HasOnlySingleMemberSets(string pattern)
    {
        for (var i = 0; i < pattern.Length; i++)
        {
            if (pattern[i] != '[')
            {
                continue;
            }

            if (i + 2 >= pattern.Length || pattern[i + 2] != ']')
            {
                return false;
            }

            i += 2;
        }

        return true;
    }
}
