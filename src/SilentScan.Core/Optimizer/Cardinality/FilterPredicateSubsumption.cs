using SilentScan.Core.Catalog;
using SilentScan.Core.Common;

namespace SilentScan.Core.Optimizer.Cardinality;

public static class FilterPredicateSubsumption
{
    public static List<IFilterPredicate> FlattenAndConjuncts(IFilterPredicate predicate)
    {
        var conjuncts = new List<IFilterPredicate>();
        void Collect(IFilterPredicate p)
        {
            if (p is AndFilterPredicate andPred)
            {
                foreach (var child in andPred.Children)
                {
                    Collect(child);
                }
            }
            else
            {
                conjuncts.Add(p);
            }
        }

        Collect(predicate);
        return conjuncts;
    }

    public static bool MatchesFilterDefinition(IFilterPredicate queryPredicate, string? filterDefinition, CatalogTable table)
    {
        if (string.IsNullOrWhiteSpace(filterDefinition))
        {
            return false;
        }

        var filterPred = FilterDefinitionParser.ParseFilterDefinition(filterDefinition, table);
        if (filterPred is null)
        {
            return false;
        }

        var requiredConjuncts = FlattenAndConjuncts(filterPred);
        var queryConjuncts = FlattenAndConjuncts(queryPredicate);

        return requiredConjuncts.All(req => queryConjuncts.Any(q => ConjunctSubsumes(q, req, table)));
    }

    public static bool TryMatchFilteredStatistics(
        IReadOnlyList<IFilterPredicate> queryConjuncts,
        string? filterDefinition,
        CatalogTable table,
        out List<IFilterPredicate> remainingConjuncts)
    {
        remainingConjuncts = [];
        if (string.IsNullOrWhiteSpace(filterDefinition))
        {
            return false;
        }

        var filterPred = FilterDefinitionParser.ParseFilterDefinition(filterDefinition, table);
        if (filterPred is null)
        {
            return false;
        }

        var requiredConjuncts = FlattenAndConjuncts(filterPred);
        if (requiredConjuncts.Count == 0)
        {
            return false;
        }

        var consumedQueryIndices = new HashSet<int>();
        foreach (var req in requiredConjuncts)
        {
            var matched = false;
            for (var i = 0; i < queryConjuncts.Count; i++)
            {
                var q = queryConjuncts[i];
                if (ConjunctSubsumes(q, req, table))
                {
                    matched = true;
                    if (AreEquivalentConjuncts(q, req, table))
                    {
                        consumedQueryIndices.Add(i);
                    }

                    break;
                }
            }

            if (!matched)
            {
                return false;
            }
        }

        for (var i = 0; i < queryConjuncts.Count; i++)
        {
            if (!consumedQueryIndices.Contains(i))
            {
                remainingConjuncts.Add(queryConjuncts[i]);
            }
        }

        return true;
    }

    public static bool ConjunctSubsumes(IFilterPredicate queryConjunct, IFilterPredicate requiredConjunct, CatalogTable table)
    {
        return requiredConjunct switch
        {
            ColumnComparisonPredicate { IsUnknownVariable: false, ConstantValue: not null } reqCmp =>
                ComparisonSubsumedBy(queryConjunct, reqCmp, table),
            ColumnInListPredicate { IsNot: false, HasUnknownVariables: false } reqIn =>
                InListSubsumedBy(queryConjunct, reqIn, table),
            ColumnNullPredicate reqNull when queryConjunct is ColumnNullPredicate qNull
                && string.Equals(qNull.ColumnName, reqNull.ColumnName, StringComparison.OrdinalIgnoreCase)
                => qNull.IsNotNull == reqNull.IsNotNull,
            ColumnNullPredicate { IsNotNull: true } reqNotNull => queryConjunct switch
            {
                ColumnComparisonPredicate qCmp => string.Equals(qCmp.ColumnName, reqNotNull.ColumnName, StringComparison.OrdinalIgnoreCase)
                    && (!qCmp.IsDistinctFrom
                        || (qCmp.Operator == ComparisonOperator.Equal && qCmp.ConstantValue is not null)
                        || (qCmp.Operator == ComparisonOperator.NotEqual && !qCmp.IsUnknownVariable && qCmp.ConstantValue is null)),
                ColumnBetweenPredicate qBtw => string.Equals(qBtw.ColumnName, reqNotNull.ColumnName, StringComparison.OrdinalIgnoreCase),
                ColumnInListPredicate qIn => string.Equals(qIn.ColumnName, reqNotNull.ColumnName, StringComparison.OrdinalIgnoreCase) && qIn.Values.All(v => v is not null),
                ColumnLikePredicate qLike => string.Equals(qLike.ColumnName, reqNotNull.ColumnName, StringComparison.OrdinalIgnoreCase),
                _ => false,
            },
            _ => false,
        };
    }

    private static bool AreEquivalentConjuncts(IFilterPredicate queryConjunct, IFilterPredicate requiredConjunct, CatalogTable table)
    {
        if (queryConjunct is ColumnComparisonPredicate { IsUnknownVariable: false, ConstantValue: not null } qCmp
            && requiredConjunct is ColumnComparisonPredicate { IsUnknownVariable: false, ConstantValue: not null } reqCmp
            && string.Equals(qCmp.ColumnName, reqCmp.ColumnName, StringComparison.OrdinalIgnoreCase))
        {
            return qCmp.Operator == reqCmp.Operator
                && Compare(table, qCmp.ColumnName, qCmp.ConstantValue, reqCmp.ConstantValue) == 0;
        }

        if (queryConjunct is ColumnNullPredicate qNull
            && requiredConjunct is ColumnNullPredicate reqNull
            && string.Equals(qNull.ColumnName, reqNull.ColumnName, StringComparison.OrdinalIgnoreCase))
        {
            return qNull.IsNotNull == reqNull.IsNotNull;
        }

        if (queryConjunct is ColumnInListPredicate { IsNot: false, HasUnknownVariables: false } qIn
            && requiredConjunct is ColumnInListPredicate { IsNot: false, HasUnknownVariables: false } reqIn
            && string.Equals(qIn.ColumnName, reqIn.ColumnName, StringComparison.OrdinalIgnoreCase))
        {
            return qIn.Values.All(qv => qv is not null && reqIn.Values.Any(rv => rv is not null && Compare(table, qIn.ColumnName, qv, rv) == 0))
                && reqIn.Values.All(rv => rv is not null && qIn.Values.Any(qv => qv is not null && Compare(table, qIn.ColumnName, qv, rv) == 0));
        }

        return false;
    }

    private static bool InListSubsumedBy(IFilterPredicate queryConjunct, ColumnInListPredicate reqIn, CatalogTable table)
    {
        if (queryConjunct is ColumnComparisonPredicate { Operator: ComparisonOperator.Equal, IsUnknownVariable: false, ConstantValue: not null } qEq
            && string.Equals(qEq.ColumnName, reqIn.ColumnName, StringComparison.OrdinalIgnoreCase))
        {
            return reqIn.Values.Any(v => v is not null && Compare(table, qEq.ColumnName, qEq.ConstantValue, v) == 0);
        }

        if (queryConjunct is ColumnInListPredicate { IsNot: false, HasUnknownVariables: false } qIn
            && string.Equals(qIn.ColumnName, reqIn.ColumnName, StringComparison.OrdinalIgnoreCase)
            && qIn.Values.Count > 0)
        {
            return qIn.Values.All(qv => qv is not null && reqIn.Values.Any(rv => rv is not null && Compare(table, qIn.ColumnName, qv, rv) == 0));
        }

        return false;
    }

    private static bool ComparisonSubsumedBy(IFilterPredicate queryConjunct, ColumnComparisonPredicate reqCmp, CatalogTable table)
    {
        if (queryConjunct is ColumnComparisonPredicate { IsUnknownVariable: false, ConstantValue: not null } qCmp
            && !(qCmp.IsDistinctFrom && qCmp.Operator == ComparisonOperator.NotEqual)
            && string.Equals(qCmp.ColumnName, reqCmp.ColumnName, StringComparison.OrdinalIgnoreCase))
        {
            if (Compare(table, qCmp.ColumnName, qCmp.ConstantValue, reqCmp.ConstantValue) is not { } cmp)
            {
                return false;
            }

            return reqCmp.Operator switch
            {
                ComparisonOperator.Equal => qCmp.Operator == ComparisonOperator.Equal && cmp == 0,
                ComparisonOperator.NotEqual => (qCmp.Operator == ComparisonOperator.NotEqual && cmp == 0)
                    || (qCmp.Operator == ComparisonOperator.Equal && cmp != 0)
                    || (qCmp.Operator == ComparisonOperator.GreaterThan && cmp >= 0)
                    || (qCmp.Operator == ComparisonOperator.GreaterThanOrEqual && cmp > 0)
                    || (qCmp.Operator == ComparisonOperator.LessThan && cmp <= 0)
                    || (qCmp.Operator == ComparisonOperator.LessThanOrEqual && cmp < 0),
                ComparisonOperator.GreaterThan => (qCmp.Operator is ComparisonOperator.Equal or ComparisonOperator.GreaterThanOrEqual && cmp > 0)
                    || (qCmp.Operator == ComparisonOperator.GreaterThan && cmp >= 0),
                ComparisonOperator.GreaterThanOrEqual => qCmp.Operator is ComparisonOperator.Equal or ComparisonOperator.GreaterThan or ComparisonOperator.GreaterThanOrEqual && cmp >= 0,
                ComparisonOperator.LessThan => (qCmp.Operator is ComparisonOperator.Equal or ComparisonOperator.LessThanOrEqual && cmp < 0)
                    || (qCmp.Operator == ComparisonOperator.LessThan && cmp <= 0),
                ComparisonOperator.LessThanOrEqual => qCmp.Operator is ComparisonOperator.Equal or ComparisonOperator.LessThan or ComparisonOperator.LessThanOrEqual && cmp <= 0,
                _ => false,
            };
        }

        if (queryConjunct is ColumnBetweenPredicate { IsUnknownVariable: false, LowValue: not null, HighValue: not null } qBtw
            && string.Equals(qBtw.ColumnName, reqCmp.ColumnName, StringComparison.OrdinalIgnoreCase))
        {
            if (Compare(table, qBtw.ColumnName, qBtw.LowValue, reqCmp.ConstantValue) is not { } cmpLow
                || Compare(table, qBtw.ColumnName, qBtw.HighValue, reqCmp.ConstantValue) is not { } cmpHigh)
            {
                return false;
            }

            return reqCmp.Operator switch
            {
                ComparisonOperator.GreaterThan => cmpLow > 0 || (cmpLow == 0 && !qBtw.LowInclusive),
                ComparisonOperator.GreaterThanOrEqual => cmpLow >= 0,
                ComparisonOperator.LessThan => cmpHigh < 0 || (cmpHigh == 0 && !qBtw.HighInclusive),
                ComparisonOperator.LessThanOrEqual => cmpHigh <= 0,
                ComparisonOperator.NotEqual => cmpLow > 0 || cmpHigh < 0,
                _ => false,
            };
        }

        if (queryConjunct is ColumnInListPredicate { IsNot: false, HasUnknownVariables: false, Values.Count: > 0 } qIn
            && string.Equals(qIn.ColumnName, reqCmp.ColumnName, StringComparison.OrdinalIgnoreCase))
        {
            return qIn.Values.All(v => v is not null
                && ComparisonSubsumedBy(new ColumnComparisonPredicate(qIn.ColumnName, ComparisonOperator.Equal, v), reqCmp, table));
        }

        return false;
    }

    private static int? Compare(CatalogTable table, string columnName, object? left, object? right)
    {
        if (left is string leftText && right is string rightText)
        {
            var type = table.FindColumn(columnName)?.Type;
            if (type is not null
                && type.Category is SilentScan.Core.TypeInference.SqlTypeCategory.Char or SilentScan.Core.TypeInference.SqlTypeCategory.VarChar
                && Engine.Cardinality.EngineSqlSortOrder.SortIdOf(type.Collation) is { } sortId
                && Engine.Cardinality.EngineSqlSortOrder.IsCaseInsensitiveOrder(sortId)
                && Engine.Cardinality.EngineSqlSortOrder.TryRawBytes(leftText, false, out _)
                && Engine.Cardinality.EngineSqlSortOrder.TryRawBytes(rightText, false, out _))
            {
                return new Engine.Cardinality.SqlSortString(leftText, sortId).CompareTo(new Engine.Cardinality.SqlSortString(rightText, sortId));
            }

            if (type is not null
                && Engine.Cardinality.EngineSqlSortOrder.IsLatin1CaseInsensitiveWindowsCollation(type.Collation)
                && string.Equals(leftText, rightText, StringComparison.OrdinalIgnoreCase))
            {
                return 0;
            }

            throw new Engine.Cardinality.UnmodeledEstimateException("Comparing string constants on a column whose collation has no modelled sort order is not modelled.");
        }

        if (left is string || right is string)
        {
            return null;
        }

        return HistogramEvaluator.CompareKeys(left, right);
    }
}
