using Microsoft.Data.SqlClient;
using Microsoft.SqlServer.TransactSql.ScriptDom;
using SilentScan.Core.Catalog;
using SilentScan.Core.Optimizer.Cardinality;
using SilentScan.Core.Optimizer.Cascades;
using SilentScan.Core.Optimizer.Migration;
using SilentScan.Core.Parsing;

namespace SilentScan.Verify.Catalog;

public static class EmpiricalWorkloadProbeCollector
{
    private const int MaxProbesPerCategory = 25;

    public static async Task<EmpiricalCardinalityContext> CollectAsync(
        string connectionString,
        IReadOnlyList<SqlParseResult> parseResults,
        DatabaseCatalog catalog,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(connectionString);
        ArgumentNullException.ThrowIfNull(parseResults);
        ArgumentNullException.ThrowIfNull(catalog);

        var (filterTargets, joinTargets) = CollectProbeTargets(parseResults, catalog);
        if (filterTargets.Count == 0 && joinTargets.Count == 0)
        {
            return EmpiricalCardinalityContext.Empty;
        }

        var filterOverrides = new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase);
        var joinOverrides = new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase);

        try
        {
            await using var connection = new SqlConnection(connectionString);
            await connection.OpenAsync(cancellationToken);

            await ProbeFiltersAsync(connection, filterTargets, filterOverrides, cancellationToken);
            await ProbeJoinsAsync(connection, joinTargets, joinOverrides, cancellationToken);
        }
        catch (SqlException)
        {
            return EmpiricalCardinalityContext.Empty;
        }

        return new EmpiricalCardinalityContext(
            FilterSelectivityOverrides: filterOverrides.Count > 0 ? filterOverrides : null,
            JoinRowOverrides: joinOverrides.Count > 0 ? joinOverrides : null);
    }

    private static (List<(CatalogTable Table, IReadOnlyList<string> Columns)> Filters, List<(CatalogTable Left, string LeftCol, CatalogTable Right, string RightCol)> Joins) CollectProbeTargets(
        IReadOnlyList<SqlParseResult> parseResults,
        DatabaseCatalog catalog)
    {
        var filters = new List<(CatalogTable, IReadOnlyList<string>)>();
        var joins = new List<(CatalogTable, string, CatalogTable, string)>();
        var seenFilterKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var seenJoinKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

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
                var logical = QueryToLogicalTreeBuilder.BuildFromStatement(stmt, catalog);
                CollectFromLogicalOp(logical, filters, joins, seenFilterKeys, seenJoinKeys);
            }
        }

        return (filters, joins);
    }

    private static void CollectFromLogicalOp(
        ILogicalOp op,
        List<(CatalogTable, IReadOnlyList<string>)> filters,
        List<(CatalogTable, string, CatalogTable, string)> joins,
        HashSet<string> seenFilterKeys,
        HashSet<string> seenJoinKeys)
    {
        switch (op)
        {
            case LogSelect { Child: LogGet get } sel when get.Table.RowCount is >= SampleDataStatisticsReader.DefaultMinimumSampleRows:
                TryAddFilterTarget(get.Table, sel.Predicate, filters, seenFilterKeys);
                break;
            case LogJoin join:
                TryAddJoinTargets(join, joins, seenJoinKeys);
                CollectFromLogicalOp(join.Left, filters, joins, seenFilterKeys, seenJoinKeys);
                CollectFromLogicalOp(join.Right, filters, joins, seenFilterKeys, seenJoinKeys);
                break;
            case LogGroupBy gb:
                CollectFromLogicalOp(gb.Child, filters, joins, seenFilterKeys, seenJoinKeys);
                break;
            case LogSort sort:
                CollectFromLogicalOp(sort.Child, filters, joins, seenFilterKeys, seenJoinKeys);
                break;
            case LogTop top:
                CollectFromLogicalOp(top.Child, filters, joins, seenFilterKeys, seenJoinKeys);
                break;
            case LogUnionAll unionAll:
                CollectFromLogicalOp(unionAll.Left, filters, joins, seenFilterKeys, seenJoinKeys);
                CollectFromLogicalOp(unionAll.Right, filters, joins, seenFilterKeys, seenJoinKeys);
                break;
        }
    }

    private static void TryAddFilterTarget(
        CatalogTable table,
        IFilterPredicate predicate,
        List<(CatalogTable, IReadOnlyList<string>)> filters,
        HashSet<string> seenKeys)
    {
        if (filters.Count >= MaxProbesPerCategory || predicate is not AndFilterPredicate andPred)
        {
            return;
        }

        var cols = andPred.Children
            .OfType<ColumnComparisonPredicate>()
            .Where(c => c.Operator == ComparisonOperator.Equal)
            .Select(c => c.ColumnName)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

        if (cols.Count < 2)
        {
            return;
        }

        var key = $"{table.QualifiedName}:{string.Join(",", cols.OrderBy(c => c, StringComparer.OrdinalIgnoreCase))}";
        if (seenKeys.Add(key))
        {
            filters.Add((table, cols));
        }
    }

    private static void TryAddJoinTargets(
        LogJoin join,
        List<(CatalogTable, string, CatalogTable, string)> joins,
        HashSet<string> seenKeys)
    {
        if (joins.Count >= MaxProbesPerCategory || join.Predicates.Count == 0)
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

        var eq = join.Predicates.FirstOrDefault(p => p.Operator == ComparisonOperator.Equal);
        if (eq is null)
        {
            return;
        }

        var key = $"{leftGet.Table.QualifiedName}.{eq.LeftColumnName}={rightGet.Table.QualifiedName}.{eq.RightColumnName}";
        if (seenKeys.Add(key))
        {
            joins.Add((leftGet.Table, eq.LeftColumnName, rightGet.Table, eq.RightColumnName));
        }
    }

    private static LogGet? UnwrapGet(ILogicalOp op) => op switch
    {
        LogGet get => get,
        LogSelect { Child: var child } => UnwrapGet(child),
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
                if (probed is not null)
                {
                    filterOverrides[table.QualifiedName] = probed.EmpiricalJointSelectivity;
                }
            }
            catch (SqlException)
            {
                break;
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
                    joinOverrides["HashJoin"] = probed.JoinRows;
                    joinOverrides["MergeJoin"] = probed.JoinRows;
                    joinOverrides["NestedLoopsJoin"] = probed.JoinRows;
                }
            }
            catch (SqlException)
            {
                break;
            }
        }
    }

    private sealed class StatementCollector : TSqlFragmentVisitor
    {
        public List<TSqlStatement> Statements { get; } = [];

        public override void ExplicitVisit(SelectStatement node) => Statements.Add(node);

        public override void ExplicitVisit(InsertStatement node) => Statements.Add(node);

        public override void ExplicitVisit(UpdateStatement node) => Statements.Add(node);

        public override void ExplicitVisit(DeleteStatement node) => Statements.Add(node);
    }
}
