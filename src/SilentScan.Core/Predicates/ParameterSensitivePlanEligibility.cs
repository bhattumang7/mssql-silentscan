using Microsoft.SqlServer.TransactSql.ScriptDom;
using SilentScan.Core.Catalog;
using SilentScan.Core.Common;
using SilentScan.Core.Optimizer.Engine.Cardinality;
using SilentScan.Core.Rules;
using SilentScan.Core.TypeInference;

namespace SilentScan.Core.Predicates;

internal sealed record PspCandidate(string TableQualifiedName, CatalogColumn Column, string ParameterName, SqlType? ParameterType, bool UnderDisjunction);

internal sealed record PspSkew(Knowledge Skewed, double Ratio, PspBoundaries? Boundaries);

internal static class ParameterSensitivePlanEligibility
{
    public const long FilteredRowFloor = 100000;

    public const int SelectLevel = 160;

    public const int DataModificationLevel = 170;

    public const int DisableParameterSniffingTraceFlag = 4136;

    public const int MaxStatementCharacters = 15996;

    public const long OptionalParameterRowFloor = 10000;

    public const double OptionalParameterRowRatio = 100.0;

    private static readonly string[] SystemDatabases = ["master", "model", "msdb", "mssqlsystemresource"];

    public static bool StatementTooLargeForPlanVariants(TSqlFragment statement) => statement.LastTokenIndex - statement.FirstTokenIndex > 0
        && statement.ScriptTokenStream.Skip(statement.FirstTokenIndex).Take(statement.LastTokenIndex - statement.FirstTokenIndex + 1)
            .Sum(token => token.Text.Length) > MaxStatementCharacters;

    public static bool DatabaseGetsNoPlanVariants(string? databaseName, bool versionTwo) =>
        databaseName is not null
        && (SystemDatabases.Contains(databaseName, StringComparer.OrdinalIgnoreCase)
            || (!versionTwo && string.Equals(databaseName, "tempdb", StringComparison.OrdinalIgnoreCase)));

    public static bool SniffedValueCanLeaveNoPlanPerBranch(CatalogTable table, string columnName, StringComparer comparer)
    {
        var verdicts = table.EffectiveStatistics
            .Where(statistics => statistics.FilterDefinition is null && statistics.KeyColumns.Count > 0
                && comparer.Equals(statistics.KeyColumns[0], columnName) && statistics.HistogramSteps.Count > 0)
            .Select(statistics => HasFrequentValue(statistics.HistogramSteps))
            .ToList();
        return verdicts.Count > 0 && verdicts.TrueForAll(frequent => frequent);
    }

    private static bool HasFrequentValue(IReadOnlyList<CatalogHistogramStep> steps)
    {
        var total = steps.Sum(step => step.EqualRows + step.RangeRows);
        return steps.Any(step => (step.RangeHighKey is not null && step.EqualRows * OptionalParameterRowRatio > total)
            || (step.RangeRows > 0.0 && step.AverageRangeRows * OptionalParameterRowRatio > total));
    }

    public static IEnumerable<PspCandidate> CollectCandidates(
        IEnumerable<BooleanExpression> conjuncts,
        ScopeChain scopeChain,
        ModuleWalker walker,
        Func<string, SqlType?> parameterType,
        ISet<string> parameterNames)
    {
        foreach (var (column, variable, underDisjunction) in conjuncts.SelectMany(conjunct => EqualitiesOnVariables(conjunct, underDisjunction: false)))
        {
            if (!parameterNames.Contains(variable.Name) || walker.ResolveCatalogColumn(column, scopeChain) is not { } resolved)
            {
                continue;
            }

            yield return new PspCandidate(resolved.TableQualifiedName, resolved.Column, variable.Name, parameterType(variable.Name), underDisjunction);
        }
    }

    private static IEnumerable<(ColumnReferenceExpression Column, VariableReference Variable, bool UnderDisjunction)> EqualitiesOnVariables(
        BooleanExpression predicate,
        bool underDisjunction)
    {
        switch (predicate)
        {
            case BooleanParenthesisExpression parenthesis:
                return EqualitiesOnVariables(parenthesis.Expression, underDisjunction);
            case BooleanBinaryExpression binary:
                var disjunction = underDisjunction || binary.BinaryExpressionType == BooleanBinaryExpressionType.Or;
                return EqualitiesOnVariables(binary.FirstExpression, disjunction).Concat(EqualitiesOnVariables(binary.SecondExpression, disjunction));
            case BooleanComparisonExpression { ComparisonType: BooleanComparisonType.Equals or BooleanComparisonType.IsNotDistinctFrom } comparison:
                return comparison switch
                {
                    { FirstExpression: ColumnReferenceExpression first, SecondExpression: VariableReference second } => [(first, second, underDisjunction)],
                    { FirstExpression: VariableReference first, SecondExpression: ColumnReferenceExpression second } => [(second, first, underDisjunction)],
                    _ => [],
                };
            case InPredicate { NotDefined: false, Subquery: null, Expression: ColumnReferenceExpression column } list:
                return list.Values.OfType<VariableReference>().Select(value => (column, value, underDisjunction || list.Values.Count > 1));
            default:
                return [];
        }
    }

    public static PspSkew Skew(CatalogTable table, string columnName, StringComparer comparer, Knowledge legacyEstimator) =>
        legacyEstimator switch
        {
            Knowledge.Yes => Skew(table, columnName, comparer, legacy: true),
            Knowledge.No => Skew(table, columnName, comparer, legacy: false),
            _ => Agreed(Skew(table, columnName, comparer, legacy: false), Skew(table, columnName, comparer, legacy: true)),
        };

    private static PspSkew Agreed(PspSkew current, PspSkew legacy) =>
        current.Skewed == legacy.Skewed ? current : new PspSkew(Knowledge.Unknown, 0.0, null);

    private static PspSkew Skew(CatalogTable table, string columnName, StringComparer comparer, bool legacy)
    {
        var verdicts = table.EffectiveStatistics
            .Where(statistics => statistics.FilterDefinition is null && statistics.KeyColumns.Count > 0
                && comparer.Equals(statistics.KeyColumns[0], columnName) && statistics.HistogramSteps.Count > 0)
            .Select(statistics => Skew(statistics, table.RowCount, legacy))
            .Distinct()
            .ToList();
        return verdicts.Count switch
        {
            1 => verdicts[0],
            > 1 when verdicts.TrueForAll(verdict => verdict.Skewed == verdicts[0].Skewed) => verdicts[0] with { Boundaries = null },
            _ => new PspSkew(Knowledge.Unknown, 0.0, null),
        };
    }

    private static PspSkew Skew(CatalogStatisticsInfo statistics, long? tableRows, bool legacy)
    {
        var ratio = ParameterSensitiveSkew.MaxMinRatio(statistics.HistogramSteps, legacy);
        var skewed = ratio >= ParameterSensitiveSkew.SkewThreshold ? Knowledge.Yes : Knowledge.No;
        if (statistics.HistogramSteps.Count == 1 && tableRows is { } rows && statistics.Properties?.Rows is { } statisticsRows and > 0
            && (ratio * rows / statisticsRows >= ParameterSensitiveSkew.SkewThreshold) != (skewed == Knowledge.Yes))
        {
            skewed = Knowledge.Unknown;
        }

        var boundaries = ParameterSensitiveSkew.DispatcherFrequency(statistics.HistogramSteps) is { } frequency
            ? ParameterSensitiveSkew.Boundaries(frequency)
            : null;
        return new PspSkew(skewed, ratio, boundaries);
    }

    public static IEnumerable<BooleanExpression> InnerJoinConjuncts(IEnumerable<TableReference>? tableReferences) =>
        (tableReferences ?? [])
            .SelectMany(PredicateTreeWalker.FlattenJoinNodes)
            .Where(join => join.QualifiedJoinType == QualifiedJoinType.Inner)
            .SelectMany(join => PredicateTreeWalker.FlattenAnd(join.SearchCondition));

    public static Knowledge ParameterIsEligible(SqlType? parameterType) => parameterType switch
    {
        null => Knowledge.Unknown,
        { IsMax: true } or { Category: SqlTypeCategory.Text or SqlTypeCategory.NText or SqlTypeCategory.Image or SqlTypeCategory.Xml } => Knowledge.No,
        _ => Knowledge.Yes,
    };

    public static Knowledge TypesAreCompatible(SqlType? columnType, SqlType? parameterType)
    {
        if (columnType is null || parameterType is null)
        {
            return Knowledge.Unknown;
        }

        if (columnType.IsStringFamily && parameterType.IsStringFamily
            && columnType.Length is { } colLen && parameterType.Length is { } paramLen
            && paramLen > colLen)
        {
            return Knowledge.No;
        }

        switch (VerdictClassifier.Classify(columnType, parameterType, otherIsLiteral: false, operatorText: "="))
        {
            case Verdict.SeekPreserved or Verdict.RangeSeek when columnType.Category != parameterType.Category:
                return OperandConversion.Compare(columnType.Category, parameterType.Category) switch
                {
                    null => Knowledge.Unknown,
                    < 0 => Knowledge.No,
                    _ => Knowledge.Yes,
                };
            case Verdict.SeekPreserved or Verdict.RangeSeek:
                if (columnType.IsStringFamily && parameterType.IsStringFamily)
                {
                    if (columnType.Length is null || parameterType.Length is null)
                    {
                        return Knowledge.Unknown;
                    }

                    return parameterType.Length > columnType.Length ? Knowledge.No : Knowledge.Yes;
                }

                return Knowledge.Yes;
            case Verdict.ScanForced or Verdict.OperandClash:
                return Knowledge.No;
            default:
                return Knowledge.Unknown;
        }
    }

    public static Knowledge HasStatistics(DatabaseCatalog catalog, CatalogTable table, string columnName)
    {
        var comparer = catalog.IdentifierComparer;
        var covered = table.Indexes.Any(index => !index.IsFiltered && !index.IsDisabled && !index.IsColumnstore && !index.IsXmlIndex
                && !index.IsSpatialIndex && !index.IsJsonIndex && index.KeyColumns.Count > 0 && comparer.Equals(index.KeyColumns[0], columnName))
            || table.EffectiveStatistics.Any(statistics => statistics.FilterDefinition is null
                && statistics.KeyColumns.Count > 0 && comparer.Equals(statistics.KeyColumns[0], columnName));
        if (covered)
        {
            return Knowledge.Yes;
        }

        return catalog.IsAutoCreateStatsOn switch
        {
            true => Knowledge.Yes,
            false => Knowledge.No,
            null => Knowledge.Unknown,
        };
    }

    public static Knowledge ReachesTheRowFloor(CatalogTable table) => table.RowCount switch
    {
        null => Knowledge.Unknown,
        < FilteredRowFloor => Knowledge.No,
        _ => Knowledge.Yes,
    };
}
