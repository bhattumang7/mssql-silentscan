using Microsoft.SqlServer.TransactSql.ScriptDom;
using SilentScan.Core.Catalog;
using SilentScan.Core.Lineage;
using SilentScan.Core.Parsing;

namespace SilentScan.Core.Predicates;

public static class CompositeIndexLeadingColumnScanner
{
    private static readonly IReadOnlyDictionary<string, ResolvedRelation> EmptyResolvedViews = new Dictionary<string, ResolvedRelation>();

    public static IReadOnlyList<CompositeIndexLeadingColumnFinding> Scan(SqlParseResult parseResult, DatabaseCatalog catalog)
    {
        var visitor = CreateRule(parseResult.SourcePath, catalog);
        var walker = new ModuleWalker(parseResult.SourcePath, catalog, EmptyResolvedViews, rules: [visitor]);
        parseResult.Fragment.Accept(walker);
    return Harvest(visitor);
    }
    internal static Visitor CreateRule(string sourcePath, DatabaseCatalog catalog) => new(sourcePath, catalog);

    internal static IReadOnlyList<CompositeIndexLeadingColumnFinding> Harvest(Visitor visitor) =>
            [
            .. visitor.Findings
                .OrderBy(f => f.SourcePath, StringComparer.Ordinal)
                .ThenBy(f => f.Line)
                .ThenBy(f => f.Column)
                .ThenBy(f => f.IndexName, StringComparer.OrdinalIgnoreCase),
        ];


    internal sealed class Visitor(string sourcePath, DatabaseCatalog catalog)
        : ConstrainedColumnStatementVisitor(sourcePath, catalog)
    {
        public List<CompositeIndexLeadingColumnFinding> Findings { get; } = [];

        protected override void InspectStatement(ConstrainedStatement statement)
        {
            if (statement.WhereConditionIsUnsatisfiable())
            {
                return;
            }

            var anyReferencedColumns = new HashSet<(string Table, string Column)>(TableColumnKeyComparer.For(Catalog));
            var referenceVisitor = new BaseColumnResolver.ColumnReferenceCollector(SourcePath, statement.ScopeChain, anyReferencedColumns, Catalog);
            statement.WhereCondition?.Accept(referenceVisitor);
            foreach (var join in statement.JoinNodes)
            {
                join.SearchCondition.Accept(referenceVisitor);
            }

            var compared = new ComparedExpressionCollector();
            statement.WhereCondition?.Accept(compared);
            foreach (var join in statement.JoinNodes)
            {
                join.SearchCondition.Accept(compared);
            }

            foreach (var table in statement.BaseTables)
            {
                var references = new HashSet<(string Table, string Column)>(anyReferencedColumns, TableColumnKeyComparer.For(Catalog));
                references.UnionWith(table.Columns
                    .Where(column => column.IsComputed
                        && ComputedColumnMatcher.DefinitionMatches(Catalog, table.QualifiedName, column.Name, compared.Expressions))
                    .Select(column => (table.QualifiedName, column.Name)));
                InspectTable(table, statement.RowFilterColumns, statement.RowFilterConstantComparedColumns, references, statement.Node);
            }
        }

        private void InspectTable(
            CatalogTable table,
            HashSet<ColumnProvenance.BaseColumn> andConstrainedColumns,
            HashSet<ColumnProvenance.BaseColumn> constantComparedColumns,
            HashSet<(string Table, string Column)> anyReferencedColumns,
            TSqlFragment node)
        {
            var usableIndexes = table.Indexes.Where(SeekPrefixWalker.IsSeekStructure).ToList();

            foreach (var index in usableIndexes.Where(i => i.KeyColumns.Count >= 2))
            {
                if (index.IsHash)
                {
                    InspectHashIndex(table, index, usableIndexes, andConstrainedColumns, constantComparedColumns, anyReferencedColumns, node);
                    continue;
                }

                if (SeekPrefixWalker.Seeks(index, column => anyReferencedColumns.Contains((table.QualifiedName, column))))
                {
                    continue;
                }

                for (var position = 1; position < index.KeyColumns.Count; position++)
                {
                    var violatingColumn = index.KeyColumns[position];
                    if (!andConstrainedColumns.Contains(new ColumnProvenance.BaseColumn(table.QualifiedName, violatingColumn, Type: null)))
                    {
                        continue;
                    }

                    if (HasAlternativeSeekPath(table, index, usableIndexes, violatingColumn, constantComparedColumns))
                    {
                        continue;
                    }

                    Findings.Add(new CompositeIndexLeadingColumnFinding(
                        table.QualifiedName, index.Name, index.KeyColumns, violatingColumn, position,
                        SourcePath, node.StartLine, node.StartColumn));
                    break;
                }
            }
        }

        private bool HasAlternativeSeekPath(
            CatalogTable table,
            CatalogIndex index,
            List<CatalogIndex> usableIndexes,
            string constrainedColumn,
            HashSet<ColumnProvenance.BaseColumn> constantComparedColumns) =>
            usableIndexes.Exists(other =>
                !ReferenceEquals(other, index)
                && SeekPrefixWalker.Seeks(other, column =>
                    Catalog.IdentifierComparer.Equals(column, constrainedColumn)
                    || constantComparedColumns.Contains(new ColumnProvenance.BaseColumn(table.QualifiedName, column, Type: null))));

        private void InspectHashIndex(
            CatalogTable table,
            CatalogIndex index,
            List<CatalogIndex> usableIndexes,
            HashSet<ColumnProvenance.BaseColumn> andConstrainedColumns,
            HashSet<ColumnProvenance.BaseColumn> constantComparedColumns,
            HashSet<(string Table, string Column)> anyReferencedColumns,
            TSqlFragment node)
        {
            var unbound = index.KeyColumns.Where(column => !anyReferencedColumns.Contains((table.QualifiedName, column))).ToList();
            var position = Enumerable.Range(0, index.KeyColumns.Count).FirstOrDefault(
                i => andConstrainedColumns.Contains(new ColumnProvenance.BaseColumn(table.QualifiedName, index.KeyColumns[i], Type: null)), -1);
            if (unbound.Count == 0
                || position < 0
                || HasAlternativeSeekPath(table, index, usableIndexes, index.KeyColumns[position], constantComparedColumns))
            {
                return;
            }

            Findings.Add(new CompositeIndexLeadingColumnFinding(
                table.QualifiedName, index.Name, index.KeyColumns, index.KeyColumns[position], position,
                SourcePath, node.StartLine, node.StartColumn, UnboundHashKeyColumns: unbound));
        }
    }
}
