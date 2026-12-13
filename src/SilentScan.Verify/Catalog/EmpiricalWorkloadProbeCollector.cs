using Microsoft.Data.SqlClient;
using Microsoft.SqlServer.TransactSql.ScriptDom;
using SilentScan.Core.Catalog;
using SilentScan.Core.Optimizer.Algebrizer;
using SilentScan.Core.Optimizer.Cardinality;
using SilentScan.Core.Optimizer.Engine;
using SilentScan.Core.Optimizer.Ir;
using SilentScan.Core.Optimizer.Migration;
using SilentScan.Core.Parsing;
using SilentScan.Core.Predicates;

namespace SilentScan.Verify.Catalog;

public static class EmpiricalWorkloadProbeCollector
{
    private const int MaxProbesPerCategory = 25;

    public static async Task<EmpiricalCardinalityContext> CollectAsync(
        string connectionString,
        IReadOnlyList<SqlParseResult> parseResults,
        DatabaseCatalog catalog,
        IReadOnlyList<ParsedDynamicSqlUnit>? dynamicSqlUnits = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(connectionString);
        ArgumentNullException.ThrowIfNull(parseResults);
        ArgumentNullException.ThrowIfNull(catalog);

        var (filterTargets, joinTargets, ascendingTargets) = CollectProbeTargets(parseResults, catalog, dynamicSqlUnits);
        if (filterTargets.Count == 0 && joinTargets.Count == 0 && ascendingTargets.Count == 0)
        {
            return EmpiricalCardinalityContext.Empty;
        }

        var filterOverrides = new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase);
        var joinOverrides = new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase);
        var ascendingOverrides = new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase);

        try
        {
            await using var connection = new SqlConnection(connectionString);
            await connection.OpenAsync(cancellationToken);

            await ProbeFiltersAsync(connection, filterTargets, filterOverrides, cancellationToken);
            await ProbeJoinsAsync(connection, joinTargets, joinOverrides, cancellationToken);
            await ProbeAscendingKeysAsync(connection, ascendingTargets, ascendingOverrides, cancellationToken);
        }
        catch (SqlException)
        {
            return EmpiricalCardinalityContext.Empty;
        }

        return new EmpiricalCardinalityContext(
            FilterSelectivityOverrides: filterOverrides.Count > 0 ? filterOverrides : null,
            JoinRowOverrides: joinOverrides.Count > 0 ? joinOverrides : null,
            AscendingKeyRowOverrides: ascendingOverrides.Count > 0 ? ascendingOverrides : null);
    }

    private static (
        List<(CatalogTable Table, IReadOnlyList<string> Columns)> Filters,
        List<(CatalogTable Left, string LeftCol, CatalogTable Right, string RightCol)> Joins,
        List<(CatalogTable Table, string Column)> AscendingKeys) CollectProbeTargets(
        IReadOnlyList<SqlParseResult> parseResults,
        DatabaseCatalog catalog,
        IReadOnlyList<ParsedDynamicSqlUnit>? dynamicSqlUnits)
    {
        var targets = new ProbeTargets();

        foreach (var parseResult in parseResults)
        {
            if (parseResult.Fragment is not TSqlFragment fragment)
            {
                continue;
            }

            var collector = new StatementCollector();
            fragment.Accept(collector);
            foreach (var stmt in collector.Statements)
            {
                var bound = SqlAlgebrizer.Bind(stmt, catalog);
                var normalized = QueryNormalizer.Normalize(bound.Root, bound.ColRefs, catalog);
                CollectFromRelOp(normalized, bound.ColRefs, targets);
            }
        }

        if (dynamicSqlUnits is { Count: > 0 })
        {
            foreach (var unit in dynamicSqlUnits)
            {
                if (unit.ParseResult.Fragment is not TSqlFragment fragment)
                {
                    continue;
                }

                var collector = new StatementCollector();
                fragment.Accept(collector);
                foreach (var stmt in collector.Statements)
                {
                    var bound = SqlAlgebrizer.Bind(stmt, unit.Catalog);
                    var normalized = QueryNormalizer.Normalize(bound.Root, bound.ColRefs, unit.Catalog);
                    CollectFromRelOp(normalized, bound.ColRefs, targets);
                }
            }
        }

        var orderedFilters = targets.Filters
            .OrderByDescending(f => f.Table.RowCount ?? 0)
            .Take(MaxProbesPerCategory)
            .ToList();
        var orderedJoins = targets.Joins
            .OrderByDescending(j => Math.Max(j.Left.RowCount ?? 0, j.Right.RowCount ?? 0))
            .Take(MaxProbesPerCategory)
            .ToList();
        var orderedAscending = targets.AscendingKeys
            .OrderByDescending(a => a.Table.RowCount ?? 0)
            .Take(MaxProbesPerCategory)
            .ToList();

        return (orderedFilters, orderedJoins, orderedAscending);
    }

    private sealed class ProbeTargets
    {
        public List<(CatalogTable Table, IReadOnlyList<string> Columns)> Filters { get; } = [];

        public List<(CatalogTable Left, string LeftCol, CatalogTable Right, string RightCol)> Joins { get; } = [];

        public List<(CatalogTable Table, string Column)> AscendingKeys { get; } = [];

        public HashSet<string> SeenFilterKeys { get; } = new(StringComparer.OrdinalIgnoreCase);

        public HashSet<string> SeenJoinKeys { get; } = new(StringComparer.OrdinalIgnoreCase);

        public HashSet<string> SeenAscendingKeys { get; } = new(StringComparer.OrdinalIgnoreCase);
    }

    private static void CollectFromRelOp(RelOp op, ColRefTable colRefs, ProbeTargets targets)
    {
        switch (op)
        {
            case RelSelect sel:
                if (UnwrapGet(sel.Child) is { } selectGet
                    && selectGet.Table.RowCount is >= SampleDataStatisticsReader.DefaultMinimumSampleRows
                    && EngineCardinalityBridge.ToFilterPredicate(sel.Predicate, colRefs) is { } filterPred)
                {
                    TryAddFilterTarget(selectGet.Table, filterPred, targets.Filters, targets.SeenFilterKeys);
                    TryAddAscendingTargets(selectGet.Table, filterPred, targets.AscendingKeys, targets.SeenAscendingKeys);
                }

                if (sel.Child is not RelGet)
                {
                    CollectFromRelOp(sel.Child, colRefs, targets);
                }

                break;
            case RelJoin join:
                TryAddJoinTargets(join, colRefs, targets.Joins, targets.SeenJoinKeys);
                CollectFromRelOp(join.Left, colRefs, targets);
                CollectFromRelOp(join.Right, colRefs, targets);
                break;
            case RelProject proj:
                CollectFromRelOp(proj.Child, colRefs, targets);
                break;
            case RelGroupBy gb:
                CollectFromRelOp(gb.Child, colRefs, targets);
                break;
            case RelSort sort:
                CollectFromRelOp(sort.Child, colRefs, targets);
                break;
            case RelSequenceProject seqProj:
                CollectFromRelOp(seqProj.Child, colRefs, targets);
                break;
            case RelTop top:
                CollectFromRelOp(top.Child, colRefs, targets);
                break;
            case RelSpool spool:
                CollectFromRelOp(spool.Child, colRefs, targets);
                break;
            case RelUnionAll unionAll:
                CollectFromRelOp(unionAll.Left, colRefs, targets);
                CollectFromRelOp(unionAll.Right, colRefs, targets);
                break;
        }
    }

    private static void TryAddFilterTarget(
        CatalogTable table,
        IFilterPredicate predicate,
        List<(CatalogTable, IReadOnlyList<string>)> filters,
        HashSet<string> seenKeys)
    {
        if (predicate is not AndFilterPredicate andPred)
        {
            return;
        }

        var cols = andPred.Children
            .OfType<ColumnComparisonPredicate>()
            .Where(c => c.Operator == ComparisonOperator.Equal && IsOrderableColumn(table.FindColumn(c.ColumnName)))
            .Select(c => c.ColumnName)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

        if (cols.Count < 2)
        {
            return;
        }

        var key = EmpiricalCardinalityContext.FilterKey(table.QualifiedName, cols);
        if (seenKeys.Add(key))
        {
            filters.Add((table, cols));
        }
    }

    private static void TryAddAscendingTargets(
        CatalogTable table,
        IFilterPredicate predicate,
        List<(CatalogTable, string)> ascendingKeys,
        HashSet<string> seenKeys)
    {
        if (predicate is ColumnComparisonPredicate { IsUnknownVariable: false, ConstantValue: not null } cmp
            && cmp.Operator is ComparisonOperator.GreaterThan or ComparisonOperator.GreaterThanOrEqual or ComparisonOperator.Equal
            && table.FindColumn(cmp.ColumnName) is { } ascCol
            && IsOrderableColumn(ascCol)
            && ascCol.Type?.Category != SilentScan.Core.TypeInference.SqlTypeCategory.Bit)
        {
            var stat = HistogramEvaluator.FindLeadingColumnStatistics(table, cmp.ColumnName);
            if (stat is not null && (stat.Properties?.ModificationCounter ?? 0) > 0)
            {
                var key = EmpiricalCardinalityContext.AscendingKey(table.QualifiedName, cmp.ColumnName);
                if (seenKeys.Add(key))
                {
                    ascendingKeys.Add((table, cmp.ColumnName));
                }
            }
        }
        else if (predicate is AndFilterPredicate andPred)
        {
            foreach (var child in andPred.Children)
            {
                TryAddAscendingTargets(table, child, ascendingKeys, seenKeys);
            }
        }
    }

    private static void TryAddJoinTargets(
        RelJoin join,
        ColRefTable colRefs,
        List<(CatalogTable, string, CatalogTable, string)> joins,
        HashSet<string> seenKeys)
    {
        if (join.Kind != JoinKind.Inner || join.Predicates.Count != 1)
        {
            return;
        }

        var leftGet = UnwrapGet(join.Left);
        var rightGet = UnwrapGet(join.Right);
        if (leftGet is null || rightGet is null)
        {
            return;
        }

        if (leftGet.Table.RowCount is not >= SampleDataStatisticsReader.DefaultMinimumSampleRows
            || rightGet.Table.RowCount is not >= SampleDataStatisticsReader.DefaultMinimumSampleRows)
        {
            return;
        }

        var preds = EngineCardinalityBridge.ToJoinPredicates(join.Predicates, colRefs);
        var eq = preds.FirstOrDefault(p => p.Operator == ComparisonOperator.Equal);
        if (eq is null)
        {
            return;
        }

        string leftCol;
        string rightCol;
        if (leftGet.Table.FindColumn(eq.LeftColumnName) is not null
            && rightGet.Table.FindColumn(eq.RightColumnName) is not null)
        {
            leftCol = eq.LeftColumnName;
            rightCol = eq.RightColumnName;
        }
        else if (leftGet.Table.FindColumn(eq.RightColumnName) is not null
            && rightGet.Table.FindColumn(eq.LeftColumnName) is not null)
        {
            leftCol = eq.RightColumnName;
            rightCol = eq.LeftColumnName;
        }
        else
        {
            return;
        }

        var key = EmpiricalCardinalityContext.JoinKey(leftGet.Table.QualifiedName, leftCol, rightGet.Table.QualifiedName, rightCol);
        if (seenKeys.Add(key))
        {
            joins.Add((leftGet.Table, leftCol, rightGet.Table, rightCol));
        }
    }

    private static RelGet? UnwrapGet(RelOp op) => op switch
    {
        RelGet get => get,
        RelSelect { Child: var child } => UnwrapGet(child),
        _ => null,
    };

    private static async Task ProbeFiltersAsync(
        SqlConnection connection,
        List<(CatalogTable Table, IReadOnlyList<string> Columns)> targets,
        Dictionary<string, double> filterOverrides,
        CancellationToken cancellationToken)
    {
        foreach (var (table, cols) in targets)
        {
            try
            {
                var probed = await SampleDataStatisticsReader.ProbeColumnCorrelationAsync(
                    connection, table, cols, cancellationToken: cancellationToken);
                var wasSampled = !table.IsMemoryOptimized && table.RowCount is > 100_000;
                if (probed is not null && (!wasSampled || probed.JointDistinctCount < probed.TotalRows * 0.5))
                {
                    filterOverrides[EmpiricalCardinalityContext.FilterKey(table.QualifiedName, cols)] = probed.EmpiricalJointSelectivity;
                }
            }
            catch (Exception ex) when (IsProbeFailure(ex))
            {
                continue;
            }
        }
    }

    private static async Task ProbeJoinsAsync(
        SqlConnection connection,
        List<(CatalogTable Left, string LeftCol, CatalogTable Right, string RightCol)> targets,
        Dictionary<string, double> joinOverrides,
        CancellationToken cancellationToken)
    {
        foreach (var (left, leftCol, right, rightCol) in targets)
        {
            try
            {
                var probed = await SampleDataStatisticsReader.ProbeJoinContainmentAsync(
                    connection, left, leftCol, right, rightCol, cancellationToken: cancellationToken);
                if (probed is not null)
                {
                    var key = EmpiricalCardinalityContext.JoinKey(left.QualifiedName, leftCol, right.QualifiedName, rightCol);
                    var wasSampled = (!left.IsMemoryOptimized && left.RowCount is > 100_000)
                        || (!right.IsMemoryOptimized && right.RowCount is > 100_000);
                    joinOverrides[key] = wasSampled
                        ? probed.EmpiricalSelectivity * (left.RowCount ?? probed.LeftRows) * (right.RowCount ?? probed.RightRows)
                        : probed.JoinRows;
                }
            }
            catch (Exception ex) when (IsProbeFailure(ex))
            {
                continue;
            }
        }
    }

    private static async Task ProbeAscendingKeysAsync(
        SqlConnection connection,
        List<(CatalogTable Table, string Column)> targets,
        Dictionary<string, double> ascendingOverrides,
        CancellationToken cancellationToken)
    {
        foreach (var (table, column) in targets)
        {
            try
            {
                var probed = await SampleDataStatisticsReader.ProbeAscendingKeyAsync(
                    connection, table, column, cancellationToken: cancellationToken);
                if (probed.ExceedsHistogramMax && probed.RowsAboveHistogramMax is > 0)
                {
                    ascendingOverrides[EmpiricalCardinalityContext.AscendingKey(table.QualifiedName, column)] =
                        probed.RowsAboveHistogramMax.Value;
                }
            }
            catch (Exception ex) when (IsProbeFailure(ex))
            {
                continue;
            }
        }
    }

    private static bool IsOrderableColumn(CatalogColumn? column)
    {
        if (column?.Type is null || column.Type.IsMax)
        {
            return false;
        }

        return column.Type.Category is not (
            SilentScan.Core.TypeInference.SqlTypeCategory.Xml
            or SilentScan.Core.TypeInference.SqlTypeCategory.Geography
            or SilentScan.Core.TypeInference.SqlTypeCategory.Geometry
            or SilentScan.Core.TypeInference.SqlTypeCategory.HierarchyId
            or SilentScan.Core.TypeInference.SqlTypeCategory.Image
            or SilentScan.Core.TypeInference.SqlTypeCategory.Text
            or SilentScan.Core.TypeInference.SqlTypeCategory.NText
            or SilentScan.Core.TypeInference.SqlTypeCategory.SqlVariant
            or SilentScan.Core.TypeInference.SqlTypeCategory.Json
            or SilentScan.Core.TypeInference.SqlTypeCategory.Vector);
    }

    private static bool IsProbeFailure(Exception ex) =>
        ex is SqlException or ArgumentException or System.Data.SqlTypes.SqlTypeException or OverflowException or InvalidCastException;

    private sealed class StatementCollector : TSqlFragmentVisitor
    {
        public List<TSqlStatement> Statements { get; } = [];

        public override void ExplicitVisit(SelectStatement node)
        {
            if (node.QueryExpression is QuerySpecification { FromClause: null })
            {
                return;
            }

            Statements.Add(node);
        }

        public override void ExplicitVisit(InsertStatement node)
        {
            if (node.InsertSpecification?.InsertSource is SelectInsertSource)
            {
                Statements.Add(node);
            }
        }

        public override void ExplicitVisit(UpdateStatement node) => Statements.Add(node);

        public override void ExplicitVisit(DeleteStatement node) => Statements.Add(node);
    }
}
