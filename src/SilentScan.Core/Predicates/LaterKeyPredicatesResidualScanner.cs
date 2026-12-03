using Microsoft.SqlServer.TransactSql.ScriptDom;
using SilentScan.Core.Catalog;
using SilentScan.Core.Lineage;
using SilentScan.Core.Parsing;

namespace SilentScan.Core.Predicates;

public static class LaterKeyPredicatesResidualScanner
{
    private static readonly IReadOnlyDictionary<string, ResolvedRelation> EmptyResolvedViews = new Dictionary<string, ResolvedRelation>();

    public static IReadOnlyList<LaterKeyPredicatesResidualFinding> Scan(SqlParseResult parseResult, DatabaseCatalog catalog)
    {
        var visitor = CreateRule(parseResult.SourcePath, catalog);
        var walker = new ModuleWalker(parseResult.SourcePath, catalog, EmptyResolvedViews, rules: [visitor]);
        parseResult.Fragment.Accept(walker);
        return Harvest(visitor);
    }

    internal static Visitor CreateRule(string sourcePath, DatabaseCatalog catalog) => new(sourcePath, catalog);

    internal static IReadOnlyList<LaterKeyPredicatesResidualFinding> Harvest(Visitor visitor) =>
        [
            .. visitor.Findings
                .OrderBy(f => f.SourcePath, StringComparer.Ordinal)
                .ThenBy(f => f.Line)
                .ThenBy(f => f.Column)
                .ThenBy(f => f.IndexName, StringComparer.OrdinalIgnoreCase),
        ];

    internal sealed class Visitor(string sourcePath, DatabaseCatalog catalog)
        : ConstrainedColumnStatementVisitor(sourcePath, catalog), IModuleRule
    {
        private readonly Stack<IList<OptimizerHint>> _selectHints = new();

        public List<LaterKeyPredicatesResidualFinding> Findings { get; } = [];

        public void OnEnterSelectStatementScope(SelectStatement node, ModuleWalker walker) => _selectHints.Push(node.OptimizerHints);

        public void OnLeaveSelectStatementScope(SelectStatement node, ModuleWalker walker) => _selectHints.Pop();

        public void OnEnterInsertStatementScope(InsertStatement node, ModuleWalker walker) => _selectHints.Push(node.OptimizerHints);

        public void OnLeaveInsertStatementScope(InsertStatement node, ModuleWalker walker) => _selectHints.Pop();

        protected override void InspectStatement(ConstrainedStatement statement)
        {
            var hints = HintsOf(statement);
            if (statement.WhereConditionIsUnsatisfiable() || hints.OfType<TableHintsOptimizerHint>().Any())
            {
                return;
            }

            var recompiles = hints.Any(hint => hint.HintKind == OptimizerHintKind.Recompile);
            var predicates = new KeyPredicateCollector(statement, SourcePath, Catalog, VariableTypes, recompiles).Collect();
            var referenced = new HashSet<(string Table, string Column)>(TableColumnKeyComparer.For(Catalog));
            statement.Node.Accept(new BaseColumnResolver.ColumnReferenceCollector(SourcePath, statement.ScopeChain, referenced, Catalog));
            var star = new StarFinder();
            statement.Node.Accept(star);
            var hinted = HintedTableNames(statement.Node);

            foreach (var table in statement.BaseTables.Where(t => IsAnalysable(t, statement, hinted)))
            {
                var facts = new TableStatementFacts(
                    table,
                    column => predicates.GetValueOrDefault((table.QualifiedName, column)),
                    referenced.Where(r => Catalog.IdentifierComparer.Equals(r.Table, table.QualifiedName)).Select(r => r.Column).ToHashSet(Catalog.IdentifierComparer),
                    star.Found,
                    Catalog.IdentifierComparer);
                foreach (var cut in LaterKeyPredicatesResidualAnalysis.Analyze(facts))
                {
                    Findings.Add(ToFinding(cut, table, statement.Node));
                }
            }
        }

        private IList<OptimizerHint> HintsOf(ConstrainedStatement statement) => statement.Node switch
        {
            UpdateStatement update => update.OptimizerHints,
            DeleteStatement delete => delete.OptimizerHints,
            _ => _selectHints.Count > 0 ? _selectHints.Peek() : [],
        };

        private bool IsAnalysable(CatalogTable table, ConstrainedStatement statement, HashSet<string> hinted) =>
            !hinted.Contains(table.Name, Catalog.IdentifierComparer)
            && statement.ScopeChain.Sum(scope => scope.Ordered.Count(entry => Catalog.IdentifierComparer.Equals(entry.Relation.QualifiedName, table.QualifiedName))) == 1;

        private static HashSet<string> HintedTableNames(TSqlFragment node)
        {
            var finder = new HintedTableFinder();
            node.Accept(finder);
            return finder.Names;
        }

        private LaterKeyPredicatesResidualFinding ToFinding(LaterKeyCut cut, CatalogTable table, TSqlFragment node) =>
            new(
                cut.Cause, table.QualifiedName, cut.Index.Name, cut.Index.KeyColumns, cut.Index.KeyColumnIsDescending,
                cut.Index.IncludedColumns, cut.Index.IsClustered, cut.CauseColumn, cut.ResidualColumns, SourcePath, node.StartLine, node.StartColumn);

        private sealed class StarFinder : TSqlFragmentVisitor
        {
            public bool Found { get; private set; }

            public override void Visit(SelectStarExpression node) => Found = true;
        }

        private sealed class HintedTableFinder : TSqlFragmentVisitor
        {
            public HashSet<string> Names { get; } = new(StringComparer.OrdinalIgnoreCase);

            public override void Visit(NamedTableReference node)
            {
                if (node.TableHints.Any(hint => hint is IndexTableHint || hint.HintKind is TableHintKind.ForceSeek or TableHintKind.ForceScan))
                {
                    Names.Add(node.SchemaObject.BaseIdentifier.Value);
                }
            }
        }
    }
}
