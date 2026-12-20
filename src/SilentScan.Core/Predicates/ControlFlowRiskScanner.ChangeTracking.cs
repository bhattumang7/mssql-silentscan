using Microsoft.SqlServer.TransactSql.ScriptDom;
using SilentScan.Core.Common;

namespace SilentScan.Core.Predicates;

public static partial class ControlFlowRiskScanner
{
    internal sealed partial class Rule
    {
        private void InspectMaskWithoutColumnTracking(QuerySpecification node, ModuleWalker walker)
        {
            var sources = new ChangeSourceCollector();
            node.FromClause?.Accept(sources);
            if (sources.Sources.Count == 0)
            {
                return;
            }

            var calls = new ColumnMaskCallCollector();
            foreach (var element in node.SelectElements)
            {
                element.Accept(calls);
            }

            node.WhereClause?.Accept(calls);
            foreach (var call in calls.Calls)
            {
                var parts = ((ColumnReferenceExpression)call.Parameters[1]).MultiPartIdentifier.Identifiers;
                var source = parts.Count > 1
                    ? sources.Sources.FirstOrDefault(s => catalog.IdentifierComparer.Equals(s.Alias?.Value, parts[^2].Value))
                    : sources.Sources.Count == 1 ? sources.Sources[0] : null;
                if (source is null)
                {
                    continue;
                }

                var table = catalog.ResolveSynonymName(SchemaObjectNameHelper.Qualify(source.Target));
                if (catalog.IsTrackedWithoutColumns(table))
                {
                    EmitRewritable(
                        ControlFlowRiskFindingKind.ChangeTrackingMaskWithoutColumnTracking,
                        call,
                        $"CHANGE_TRACKING_IS_COLUMN_IN_MASK() returns 1 for every column of {table} because it is tracked without TRACK_COLUMNS_UPDATED, so SYS_CHANGE_COLUMNS is always NULL.",
                        walker,
                        call,
                        "CAST(NULL AS INT)");
                }
            }
        }

        private sealed class ChangeSourceCollector : TSqlFragmentVisitor
        {
            public List<ChangeTableChangesTableReference> Sources { get; } = [];

            public override void Visit(ChangeTableChangesTableReference node) => Sources.Add(node);
        }

        private sealed class ColumnMaskCallCollector : TSqlFragmentVisitor
        {
            public List<FunctionCall> Calls { get; } = [];

            public override void Visit(FunctionCall node)
            {
                if (node.FunctionName.Value.Equals("CHANGE_TRACKING_IS_COLUMN_IN_MASK", StringComparison.OrdinalIgnoreCase)
                    && node.Parameters is [_, ColumnReferenceExpression { MultiPartIdentifier.Identifiers: [.., var column] }]
                    && column.Value.Equals("SYS_CHANGE_COLUMNS", StringComparison.OrdinalIgnoreCase))
                {
                    Calls.Add(node);
                }
            }

            public override void ExplicitVisit(ScalarSubquery node)
            {
            }
        }
    }
}
