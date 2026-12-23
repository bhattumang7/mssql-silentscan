using Microsoft.SqlServer.TransactSql.ScriptDom;
using SilentScan.Core.Catalog;
using SilentScan.Core.Lineage;
using SilentScan.Core.Optimizer.Algebrizer;
using SilentScan.Core.Optimizer.Ir;
using SilentScan.Core.Predicates.Normalization;

namespace SilentScan.Core.Predicates;

internal sealed record ConstrainedStatement(
    IReadOnlyList<CatalogTable> BaseTables,
    HashSet<ColumnProvenance.BaseColumn> AndConstrainedColumns,
    HashSet<ColumnProvenance.BaseColumn> AndEqualityConstrainedColumns,
    HashSet<ColumnProvenance.BaseColumn> RowFilterColumns,
    HashSet<ColumnProvenance.BaseColumn> RowFilterEqualityColumns,
    HashSet<ColumnProvenance.BaseColumn> RowFilterConstantComparedColumns,
    IReadOnlyList<(IReadOnlyDictionary<string, ScopeEntry> ByAlias, IReadOnlyList<ScopeEntry> Ordered)> ScopeChain,
    IReadOnlyList<QualifiedJoin> JoinNodes,
    BooleanExpression? WhereCondition,
    TSqlFragment Node,
    ModuleWalker Walker)
{
    public bool WhereConditionIsUnsatisfiable() =>
        PredicateSurvivalAnalyzer.IsUnsatisfiable(
            WhereCondition, columnRef => Walker.ResolveColumnFacts(columnRef, ScopeChain));
}

internal abstract class ConstrainedColumnStatementVisitor(string sourcePath, DatabaseCatalog catalog) : VariableTrackingModuleRule(catalog), IModuleRule
{
    private static readonly IReadOnlyDictionary<string, ResolvedRelation> EmptyResolvedViews = new Dictionary<string, ResolvedRelation>();

    protected string SourcePath { get; } = sourcePath;

    private readonly Stack<bool> _emptySelects = new();

    protected abstract void InspectStatement(ConstrainedStatement statement);

    public virtual void OnEnterSelectStatementScope(SelectStatement node, ModuleWalker walker) =>
        _emptySelects.Push(NormalizesToNoRows(node, walker));

    public virtual void OnLeaveSelectStatementScope(SelectStatement node, ModuleWalker walker)
    {
        if (_emptySelects.Count > 0)
        {
            _emptySelects.Pop();
        }
    }

    protected bool IsProvablyEmpty(ConstrainedStatement statement) =>
        statement.WhereConditionIsUnsatisfiable()
        || (statement.Node is TSqlStatement tsqlStatement
            ? NormalizesToNoRows(tsqlStatement, statement.Walker)
            : _emptySelects.Count > 0 && _emptySelects.Peek());

    private bool NormalizesToNoRows(TSqlStatement statement, ModuleWalker walker)
    {
        var bound = SqlAlgebrizer.Bind(statement, Catalog);
        bound.ColRefs.VariableTypes = VariableTypes;
        return bound.Root is not RelUnmodeled
            && ReadsNoRows(QueryNormalizer.Normalize(bound.Root, bound.ColRefs, Catalog, walker.LiteralBindingOf(statement), bound.QueryHints));
    }

    private static bool ReadsNoRows(RelOp op) => op switch
    {
        RelConstTableGet { RowCount: 0 } => true,
        RelProject project => ReadsNoRows(project.Child),
        RelSort sort => ReadsNoRows(sort.Child),
        RelGroupBy { GroupByCols.Count: 0 } scalarAggregate => ReadsNoRows(scalarAggregate.Child),
        _ => false,
    };

    public void OnEnterQuerySpecificationScope(QuerySpecification node, ScopeChain scopeChain, ModuleWalker walker) =>
        Inspect(node.FromClause, node.WhereClause?.SearchCondition, node, walker);

    public void OnEnterUpdateStatementScope(UpdateStatement node, ScopeChain scopeChain, ModuleWalker walker)
    {
        var spec = node.UpdateSpecification;
        var cteRelations = CteResolver.Resolve(node.WithCtesAndXmlNamespaces, Catalog, EmptyResolvedViews, SourcePath, ledger: null);
        var (byAlias, ordered) = FromScopeResolver.ResolveForDataModification(spec.Target, spec.FromClause, ResolutionContext(cteRelations));
        Inspect(byAlias, ordered, spec.FromClause, spec.WhereClause?.SearchCondition, node, walker);
    }

    public void OnEnterDeleteStatementScope(DeleteStatement node, ScopeChain scopeChain, ModuleWalker walker)
    {
        var spec = node.DeleteSpecification;
        var cteRelations = CteResolver.Resolve(node.WithCtesAndXmlNamespaces, Catalog, EmptyResolvedViews, SourcePath, ledger: null);
        var (byAlias, ordered) = FromScopeResolver.ResolveForDataModification(spec.Target, spec.FromClause, ResolutionContext(cteRelations));
        Inspect(byAlias, ordered, spec.FromClause, spec.WhereClause?.SearchCondition, node, walker);
    }

    private FromScopeResolver.ResolutionContext ResolutionContext(IReadOnlyDictionary<string, ResolvedRelation> cteRelations) =>
        new(Catalog, EmptyResolvedViews, SourcePath, Ledger: null, cteRelations, ProcScope: null);

    private void Inspect(FromClause? fromClause, BooleanExpression? whereCondition, TSqlFragment node, ModuleWalker walker)
    {
        if (fromClause is null)
        {
            return;
        }

        var (byAlias, ordered) = FromScopeResolver.Resolve(fromClause, ResolutionContext(walker.CurrentCteRelations()));
        Inspect(byAlias, ordered, fromClause, whereCondition, node, walker);
    }

    private void Inspect(
        IReadOnlyDictionary<string, ScopeEntry> byAlias, IReadOnlyList<ScopeEntry> ordered,
        FromClause? fromClause, BooleanExpression? whereCondition, TSqlFragment node, ModuleWalker walker)
    {
        var baseTables = ordered
            .Where(e => !e.IsViewLayer && e.Relation.QualifiedName is not null)
            .Select(e => e.Relation.QualifiedName!)
            .Distinct(Catalog.IdentifierComparer)
            .Select(name => Catalog.Find(name))
            .Where(t => t is not null && t.Kind == CatalogTableKind.Table)
            .Select(t => t!)
            .ToList();

        if (baseTables.Count == 0)
        {
            return;
        }

        var scopeChain = new List<(IReadOnlyDictionary<string, ScopeEntry> ByAlias, IReadOnlyList<ScopeEntry> Ordered)> { (byAlias, ordered) };
        var joinNodes = fromClause is null ? [] : fromClause.TableReferences.SelectMany(PredicateTreeWalker.FlattenJoinNodes).ToList();

        var andComparisons = joinNodes
            .SelectMany(j => PredicateTreeWalker.FlattenAnd(j.SearchCondition))
            .Concat(PredicateTreeWalker.FlattenAnd(whereCondition))
            .OfType<BooleanComparisonExpression>()
            .ToList();

        var andConstrainedColumns = andComparisons
            .SelectMany(c => BaseColumnResolver.ResolveBothSides(c, SourcePath, scopeChain, Catalog))
            .ToHashSet(TableColumnKeyComparer.For(Catalog));

        var andEqualityConstrainedColumns = andComparisons
            .Where(c => c.ComparisonType == BooleanComparisonType.Equals)
            .SelectMany(c => BaseColumnResolver.ResolveAgainstColumnFreeSide(c, SourcePath, scopeChain, Catalog))
            .ToHashSet(TableColumnKeyComparer.For(Catalog));

        var rowFilterComparisons = joinNodes
            .SelectMany(j => PredicateTreeWalker.FlattenAnd(j.SearchCondition)
                .OfType<BooleanComparisonExpression>()
                .Where(c => !IsConstantOnPreservedSide(c.FirstExpression, c.SecondExpression, j)))
            .Concat(PredicateTreeWalker.FlattenAnd(whereCondition).OfType<BooleanComparisonExpression>())
            .ToList();

        var rowFilterColumns = rowFilterComparisons
            .SelectMany(c => BaseColumnResolver.ResolveBothSides(c, SourcePath, scopeChain, Catalog))
            .ToHashSet(TableColumnKeyComparer.For(Catalog));

        var rowFilterConstantComparedColumns = rowFilterComparisons
            .SelectMany(c => BaseColumnResolver.ResolveAgainstColumnFreeSide(c, SourcePath, scopeChain, Catalog))
            .ToHashSet(TableColumnKeyComparer.For(Catalog));

        var rowFilterEqualityColumns = rowFilterComparisons
            .Where(c => c.ComparisonType == BooleanComparisonType.Equals)
            .SelectMany(c => BaseColumnResolver.ResolveAgainstColumnFreeSide(c, SourcePath, scopeChain, Catalog))
            .ToHashSet(TableColumnKeyComparer.For(Catalog));

        rowFilterEqualityColumns.UnionWith(joinNodes
            .SelectMany(j => PredicateTreeWalker.FlattenAnd(j.SearchCondition)
                .OfType<InPredicate>()
                .Where(i => !IsConstantOnPreservedSide(i.Expression, i.Values.FirstOrDefault(), j)))
            .Concat(PredicateTreeWalker.FlattenAnd(whereCondition).OfType<InPredicate>())
            .Where(i => !i.NotDefined && i.Subquery is null && !i.Values.Any(BaseColumnResolver.ContainsColumnReference))
            .Select(i => BaseColumnResolver.ResolveBaseColumn(i.Expression, SourcePath, scopeChain, Catalog))
            .OfType<ColumnProvenance.BaseColumn>());

        InspectStatement(new ConstrainedStatement(
            baseTables, andConstrainedColumns, andEqualityConstrainedColumns, rowFilterColumns, rowFilterEqualityColumns, rowFilterConstantComparedColumns,
            scopeChain, joinNodes, whereCondition, node, walker));
    }

    private bool IsConstantOnPreservedSide(ScalarExpression first, ScalarExpression? second, QualifiedJoin join)
    {
        var preservedBranches = join.QualifiedJoinType switch
        {
            QualifiedJoinType.LeftOuter => new[] { join.FirstTableReference },
            QualifiedJoinType.RightOuter => new[] { join.SecondTableReference },
            QualifiedJoinType.FullOuter => new[] { join.FirstTableReference, join.SecondTableReference },
            _ => [],
        };

        if (preservedBranches.Length == 0 || second is null)
        {
            return false;
        }

        var firstFree = !BaseColumnResolver.ContainsColumnReference(first);
        var secondFree = !BaseColumnResolver.ContainsColumnReference(second);
        if (firstFree == secondFree)
        {
            return false;
        }

        var collector = new ColumnAliasHelpers.RawColumnReferenceCollector();
        (firstFree ? second : first).Accept(collector);

        var preservedAliases = preservedBranches
            .SelectMany(PredicateTreeWalker.FlattenNamedTables)
            .Select(Common.SchemaObjectNameHelper.AliasOf)
            .ToHashSet(Catalog.IdentifierComparer);

        return collector.References.All(r =>
            r.MultiPartIdentifier is not { Identifiers: { Count: >= 2 } ids } || preservedAliases.Contains(ids[^2].Value));
    }
}
