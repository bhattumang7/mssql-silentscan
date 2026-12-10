using Microsoft.SqlServer.TransactSql.ScriptDom;
using SilentScan.Core.Catalog;
using SilentScan.Core.Common;
using SilentScan.Core.Rules;
using SilentScan.Core.TypeInference;

namespace SilentScan.Core.Predicates;

internal sealed record PspCandidate(string TableQualifiedName, CatalogColumn Column, string ParameterName, SqlType? ParameterType);

internal static class ParameterSensitivePlanEligibility
{
    public const long FilteredRowFloor = 100000;

    public const int SelectLevel = 160;

    public const int DataModificationLevel = 170;

    public const int DisableParameterSniffingTraceFlag = 4136;

    public static IEnumerable<PspCandidate> CollectCandidates(
        IEnumerable<BooleanExpression> conjuncts,
        ScopeChain scopeChain,
        ModuleWalker walker,
        Func<string, SqlType?> parameterType,
        ISet<string> parameterNames)
    {
        foreach (var comparison in conjuncts.OfType<BooleanComparisonExpression>())
        {
            if (comparison.ComparisonType is not (BooleanComparisonType.Equals or BooleanComparisonType.IsNotDistinctFrom))
            {
                continue;
            }

            var (column, variable) = comparison switch
            {
                { FirstExpression: ColumnReferenceExpression first, SecondExpression: VariableReference second } => (first, second),
                { FirstExpression: VariableReference first, SecondExpression: ColumnReferenceExpression second } => (second, first),
                _ => (null, null),
            };

            if (column is null || variable is null || !parameterNames.Contains(variable.Name)
                || walker.ResolveCatalogColumn(column, scopeChain) is not { } resolved)
            {
                continue;
            }

            yield return new PspCandidate(resolved.TableQualifiedName, resolved.Column, variable.Name, parameterType(variable.Name));
        }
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
