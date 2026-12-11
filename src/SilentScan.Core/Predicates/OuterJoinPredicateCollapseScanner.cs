using Microsoft.SqlServer.TransactSql.ScriptDom;
using SilentScan.Core.Catalog;
using SilentScan.Core.Lineage;
using SilentScan.Core.Optimizer.Algebrizer;
using SilentScan.Core.Optimizer.Ir;
using SilentScan.Core.Parsing;
using SilentScan.Core.Common;

namespace SilentScan.Core.Predicates;

public static class OuterJoinPredicateCollapseScanner
{
    public static IReadOnlyList<OuterJoinPredicateCollapseFinding> Scan(SqlParseResult parseResult, DatabaseCatalog? catalog = null)
    {
        var rule = CreateRule(parseResult.SourcePath, catalog, parseResult.Fragment);
        var walker = new ModuleWalker(parseResult.SourcePath, catalog ?? new DatabaseCatalog(), EmptyResolvedViews, rules: [rule]);
        parseResult.Fragment.Accept(walker);
        return Harvest(rule);
    }

    internal static Rule CreateRule(string sourcePath, DatabaseCatalog? catalog, TSqlFragment fragment) =>
        new(
            sourcePath,
            catalog ?? new DatabaseCatalog(),
            SetOptionByStatementResolver.Resolve(fragment, SetOptions.ConcatNullYieldsNull, setting: false),
            SetOptionByStatementResolver.Resolve(fragment, SetOptions.AnsiNulls, setting: false));

    internal static IReadOnlyList<OuterJoinPredicateCollapseFinding> Harvest(Rule rule) =>
        [
            .. rule.Findings
                .OrderBy(f => f.SourcePath, StringComparer.Ordinal)
                .ThenBy(f => f.Line)
                .ThenBy(f => f.Column),
        ];

    private static readonly IReadOnlyDictionary<string, ResolvedRelation> EmptyResolvedViews = new Dictionary<string, ResolvedRelation>();

    internal sealed class Rule(
        string sourcePath,
        DatabaseCatalog catalog,
        IReadOnlyDictionary<TSqlStatement, bool> concatNullYieldsNullOffByStatement,
        IReadOnlyDictionary<TSqlStatement, bool> ansiNullsOffByStatement) : IModuleRule
    {
        private bool _concatNullYieldsNullOff;

        private bool _statementAnsiNullsOff;

        private bool _ansiNullsOff;

        private readonly List<(OuterJoinPredicateCollapseFinding Finding, AliasNullSide Side)> _hits = [];

        public List<OuterJoinPredicateCollapseFinding> Findings { get; } = [];

        public void OnEnterSelectStatementScope(SelectStatement node, ModuleWalker walker) => UpdateCurrentState(node);

        public void OnEnterInsertStatementScope(InsertStatement node, ModuleWalker walker) => UpdateCurrentState(node);

        public void OnEnterQuerySpecificationScope(QuerySpecification node, ScopeChain scopeChain, ModuleWalker walker) =>
            Inspect(node.FromClause, node.WhereClause, scopeChain, walker);

        public void OnEnterUpdateStatementScope(UpdateStatement node, ScopeChain scopeChain, ModuleWalker walker)
        {
            UpdateCurrentState(node);
            Inspect(node.UpdateSpecification.FromClause, node.UpdateSpecification.WhereClause, scopeChain, walker);
        }

        public void OnEnterDeleteStatementScope(DeleteStatement node, ScopeChain scopeChain, ModuleWalker walker)
        {
            UpdateCurrentState(node);
            Inspect(node.DeleteSpecification.FromClause, node.DeleteSpecification.WhereClause, scopeChain, walker);
        }

        private void UpdateCurrentState(TSqlStatement statement)
        {
            _concatNullYieldsNullOff = concatNullYieldsNullOffByStatement.GetValueOrDefault(statement);
            _statementAnsiNullsOff = ansiNullsOffByStatement.GetValueOrDefault(statement);
        }

        private void Inspect(FromClause? fromClause, WhereClause? whereClause, ScopeChain scopeChain, ModuleWalker walker)
        {
            _ansiNullsOff = walker.RunsWithAnsiNullsOff(_statementAnsiNullsOff);

            if (fromClause is null)
            {
                return;
            }

            if (whereClause?.SearchCondition is { } searchCondition)
            {
                var nullSupplyingAliases = CollectNullSupplyingAliases(fromClause.TableReferences, catalog.IdentifierComparer);
                if (nullSupplyingAliases.Count > 0)
                {
                    InspectCondition(searchCondition, nullSupplyingAliases, scopeChain);
                }
            }

            foreach (var top in fromClause.TableReferences)
            {
                foreach (var join in PredicateTreeWalker.FlattenJoinNodes(top))
                {
                    if (join.QualifiedJoinType != QualifiedJoinType.Inner || join.SearchCondition is null)
                    {
                        continue;
                    }

                    var innerNullSupplyingAliases = CollectNullSupplyingAliases([join.FirstTableReference, join.SecondTableReference], catalog.IdentifierComparer);
                    if (innerNullSupplyingAliases.Count > 0)
                    {
                        InspectCondition(join.SearchCondition, innerNullSupplyingAliases, scopeChain);
                    }
                }
            }
        }

        private void InspectCondition(
            BooleanExpression searchCondition,
            Dictionary<string, AliasNullSide> nullSupplyingAliases,
            ScopeChain scopeChain)
        {
            _hits.Clear();
            foreach (var conjunct in PredicateTreeWalker.FlattenAnd(searchCondition))
            {
                InspectConjunct(conjunct, nullSupplyingAliases, scopeChain);
            }

            var rejectedFullJoinBranches = _hits
                .Where(h => h.Side.FullJoin is not null)
                .Select(h => (h.Side.FullJoin, h.Side.IsFirstBranch))
                .ToHashSet();
            foreach (var (finding, side) in _hits)
            {
                if (side.OuterJoin is { } outerJoin && ForeignKeyJoinGuarantee.MatchesEveryPreservedRow(outerJoin, catalog, nullSupplyingAliases.ContainsKey))
                {
                    continue;
                }

                if (side.FullJoin is null
                    || (rejectedFullJoinBranches.Contains((side.FullJoin, true)) && rejectedFullJoinBranches.Contains((side.FullJoin, false))))
                {
                    Findings.Add(finding);
                }
            }
        }

        private void InspectConjunct(BooleanExpression conjunct, Dictionary<string, AliasNullSide> nullSupplyingAliases, ScopeChain scopeChain)
        {
            if (_ansiNullsOff || _concatNullYieldsNullOff)
            {
                InspectConjunctLegacySetOptions(conjunct, nullSupplyingAliases, scopeChain);
                return;
            }

            var colRefs = new ColRefTable();
            var bindings = new List<(string Alias, string Column, ColRefId ColRef)>();
            var colRefNodes = new List<(ColumnReferenceExpression Node, string Alias, string ColumnName, AliasNullSide Side, ColRefId ColRef)>();
            var collector = new ColumnAliasHelpers.RawColumnReferenceCollector();
            conjunct.Accept(collector);
            var seen = new Dictionary<(string Alias, string Column), ColRefId>();
            foreach (var colNode in collector.References)
            {
                var ids = colNode.MultiPartIdentifier?.Identifiers;
                if (ids is null || ids.Count == 0)
                {
                    continue;
                }

                var colName = ids[^1].Value;
                var qualifier = ids.Count >= 2 ? ids[^2].Value : ResolveUnqualifiedAlias(colName, scopeChain);
                if (qualifier is null)
                {
                    continue;
                }

                var key = (qualifier.ToUpperInvariant(), colName.ToUpperInvariant());
                if (!seen.TryGetValue(key, out var cid))
                {
                    var catTable = nullSupplyingAliases.TryGetValue(qualifier, out var s)
                        ? catalog.Find(s.TableQualifiedName)
                        : null;
                    var catCol = catTable?.FindColumn(colName, catalog.IdentifierComparer);
                    cid = catTable is not null && catCol is not null
                        ? colRefs.AllocateBaseColumn(catTable, catCol, qualifier)
                        : colRefs.AllocateComputed($"{qualifier}.{colName}", null, isNullable: true);
                    seen[key] = cid;
                    bindings.Add((qualifier, colName, cid));
                }

                if (nullSupplyingAliases.TryGetValue(qualifier, out var side))
                {
                    colRefNodes.Add((colNode, qualifier, colName, side, cid));
                }
            }

            if (colRefNodes.Count == 0)
            {
                return;
            }

            var bound = SqlAlgebrizer.BindStandaloneFilter(conjunct, bindings, colRefs, catalog);
            foreach (var (colNode, _, colName, side, cid) in colRefNodes)
            {
                if (bound.IsNullRejecting(cid))
                {
                    _hits.Add((
                        new OuterJoinPredicateCollapseFinding(
                            side.Kind,
                            side.TableQualifiedName,
                            colName,
                            sourcePath,
                            colNode.StartLine,
                            colNode.StartColumn),
                        side));
                }
            }
        }

        private void InspectConjunctLegacySetOptions(BooleanExpression conjunct, Dictionary<string, AliasNullSide> nullSupplyingAliases, ScopeChain scopeChain)
        {
            var unwrapped = conjunct;
            while (unwrapped is BooleanParenthesisExpression paren)
            {
                unwrapped = paren.Expression;
            }

            switch (unwrapped)
            {
                case BooleanBinaryExpression { BinaryExpressionType: BooleanBinaryExpressionType.Or }:
                    return;

                case BooleanNotExpression not:
                    InspectNegatedConjunct(not.Expression, nullSupplyingAliases, scopeChain);
                    return;

                case BooleanComparisonExpression cmp when !CanMatchNull(cmp):
                    InspectOperand(cmp.FirstExpression, nullSupplyingAliases, scopeChain);
                    InspectOperand(cmp.SecondExpression, nullSupplyingAliases, scopeChain);
                    break;

                case BooleanTernaryExpression between:
                    InspectOperand(between.FirstExpression, nullSupplyingAliases, scopeChain);
                    if (between.TernaryExpressionType == BooleanTernaryExpressionType.Between)
                    {
                        InspectOperand(between.SecondExpression, nullSupplyingAliases, scopeChain);
                        InspectOperand(between.ThirdExpression, nullSupplyingAliases, scopeChain);
                    }
                    break;

                case DistinctPredicate distinct:
                    InspectDistinctPredicate(distinct, negated: false, nullSupplyingAliases, scopeChain);
                    break;

                case InPredicate inPredicate when !KeepsNull(inPredicate, negated: false):
                    InspectOperand(inPredicate.Expression, nullSupplyingAliases, scopeChain);
                    break;

                case LikePredicate like:
                    InspectOperand(like.FirstExpression, nullSupplyingAliases, scopeChain);
                    InspectOperand(like.SecondExpression, nullSupplyingAliases, scopeChain);
                    break;

                case BooleanIsNullExpression { IsNot: true } isNotNull:
                    InspectOperand(isNotNull.Expression, nullSupplyingAliases, scopeChain);
                    break;
            }
        }

        private void InspectNegatedConjunct(BooleanExpression negated, Dictionary<string, AliasNullSide> nullSupplyingAliases, ScopeChain scopeChain)
        {
            while (negated is BooleanParenthesisExpression paren)
            {
                negated = paren.Expression;
            }

            switch (negated)
            {
                case BooleanComparisonExpression cmp when !CanMatchNull(cmp):
                    InspectOperand(cmp.FirstExpression, nullSupplyingAliases, scopeChain);
                    InspectOperand(cmp.SecondExpression, nullSupplyingAliases, scopeChain);
                    break;
                case BooleanIsNullExpression { IsNot: false } isNull:
                    InspectOperand(isNull.Expression, nullSupplyingAliases, scopeChain);
                    break;
                case DistinctPredicate distinct:
                    InspectDistinctPredicate(distinct, negated: true, nullSupplyingAliases, scopeChain);
                    break;
                case BooleanNotExpression innerNot:
                    InspectConjunct(innerNot.Expression, nullSupplyingAliases, scopeChain);
                    break;
                case InPredicate inPredicate when !KeepsNull(inPredicate, negated: true):
                    InspectOperand(inPredicate.Expression, nullSupplyingAliases, scopeChain);
                    break;
                case LikePredicate like:
                    InspectOperand(like.FirstExpression, nullSupplyingAliases, scopeChain);
                    InspectOperand(like.SecondExpression, nullSupplyingAliases, scopeChain);
                    break;
                case BooleanTernaryExpression between:
                    InspectOperand(between.FirstExpression, nullSupplyingAliases, scopeChain);
                    if (between.TernaryExpressionType == BooleanTernaryExpressionType.NotBetween)
                    {
                        InspectOperand(between.SecondExpression, nullSupplyingAliases, scopeChain);
                        InspectOperand(between.ThirdExpression, nullSupplyingAliases, scopeChain);
                    }
                    break;
            }
        }

        private void InspectDistinctPredicate(
            DistinctPredicate distinct,
            bool negated,
            Dictionary<string, AliasNullSide> nullSupplyingAliases,
            ScopeChain scopeChain)
        {
            var effectiveIsNot = distinct.IsNot != negated;
            if (effectiveIsNot)
            {
                if (IsNonNullLiteral(distinct.SecondExpression))
                {
                    InspectOperand(distinct.FirstExpression, nullSupplyingAliases, scopeChain);
                }
                else if (IsNonNullLiteral(distinct.FirstExpression))
                {
                    InspectOperand(distinct.SecondExpression, nullSupplyingAliases, scopeChain);
                }
            }
            else
            {
                if (IsNullLiteral(distinct.SecondExpression))
                {
                    InspectOperand(distinct.FirstExpression, nullSupplyingAliases, scopeChain);
                }
                else if (IsNullLiteral(distinct.FirstExpression))
                {
                    InspectOperand(distinct.SecondExpression, nullSupplyingAliases, scopeChain);
                }
            }
        }

        private static bool IsNullLiteral(ScalarExpression expression) => expression switch
        {
            NullLiteral => true,
            ParenthesisExpression parenthesis => IsNullLiteral(parenthesis.Expression),
            _ => false,
        };

        private bool KeepsNull(InPredicate predicate, bool negated)
        {
            var isNegated = predicate.NotDefined != negated;
            return predicate.Subquery is not null && isNegated
                || _ansiNullsOff && (isNegated || predicate.Values.Any(IsNullOrVariable));
        }

        private bool CanMatchNull(BooleanComparisonExpression comparison) =>
            _ansiNullsOff
            && comparison.ComparisonType is BooleanComparisonType.Equals
                or BooleanComparisonType.NotEqualToBrackets or BooleanComparisonType.NotEqualToExclamation
            && (IsNullOrVariable(comparison.FirstExpression) || IsNullOrVariable(comparison.SecondExpression));

        private static bool IsNonNullLiteral(ScalarExpression expression) => expression switch
        {
            NullLiteral => false,
            Literal => true,
            ParenthesisExpression parenthesis => IsNonNullLiteral(parenthesis.Expression),
            UnaryExpression { UnaryExpressionType: UnaryExpressionType.Negative, Expression: var inner } => IsNonNullLiteral(inner),
            _ => false,
        };

        private static bool IsNullOrVariable(ScalarExpression expression) => expression switch
        {
            NullLiteral or VariableReference => true,
            ParenthesisExpression parenthesis => IsNullOrVariable(parenthesis.Expression),
            _ => false,
        };

        private void InspectOperand(ScalarExpression operand, Dictionary<string, AliasNullSide> nullSupplyingAliases, ScopeChain scopeChain)
        {
            switch (operand)
            {
                case ParenthesisExpression parenthesis:
                    InspectOperand(parenthesis.Expression, nullSupplyingAliases, scopeChain);
                    return;
                case UnaryExpression { UnaryExpressionType: UnaryExpressionType.Negative } unary:
                    InspectOperand(unary.Expression, nullSupplyingAliases, scopeChain);
                    return;
                case CastCall cast:
                    InspectOperand(cast.Parameter, nullSupplyingAliases, scopeChain);
                    return;
                case ConvertCall convert:
                    InspectOperand(convert.Parameter, nullSupplyingAliases, scopeChain);
                    return;
                case BinaryExpression { BinaryExpressionType: BinaryExpressionType.Add } when _concatNullYieldsNullOff:
                    return;
                case BinaryExpression binary:
                    InspectOperand(binary.FirstExpression, nullSupplyingAliases, scopeChain);
                    InspectOperand(binary.SecondExpression, nullSupplyingAliases, scopeChain);
                    return;
                case ColumnReferenceExpression { MultiPartIdentifier.Identifiers: { Count: > 0 } ids } columnRef:
                    var columnName = ids[^1].Value;
                    var qualifier = ids.Count >= 2 ? ids[^2].Value : ResolveUnqualifiedAlias(columnName, scopeChain);
                    if (qualifier is null || !nullSupplyingAliases.TryGetValue(qualifier, out var side))
                    {
                        return;
                    }

                    _hits.Add((
                        new OuterJoinPredicateCollapseFinding(
                            side.Kind,
                            side.TableQualifiedName,
                            columnName,
                            sourcePath,
                            columnRef.StartLine,
                            columnRef.StartColumn),
                        side));
                    return;
            }
        }

        private string? ResolveUnqualifiedAlias(string columnName, ScopeChain scopeChain)
        {
            if (scopeChain.Count == 0)
            {
                return null;
            }

            var (byAlias, _) = scopeChain[0];
            string? matchedAlias = null;
            foreach (var (alias, entry) in byAlias)
            {
                if (entry.Relation.FindColumn(columnName, catalog.IdentifierComparer) is null)
                {
                    continue;
                }

                if (matchedAlias is not null)
                {
                    return null;
                }

                matchedAlias = alias;
            }

            return matchedAlias;
        }

        private static Dictionary<string, AliasNullSide> CollectNullSupplyingAliases(IEnumerable<TableReference> tableReferences, StringComparer identifierComparer)
        {
            var result = new Dictionary<string, AliasNullSide>(identifierComparer);
            foreach (var top in tableReferences)
            {
                foreach (var join in PredicateTreeWalker.FlattenJoinNodes(top))
                {
                    switch (join.QualifiedJoinType)
                    {
                        case QualifiedJoinType.LeftOuter:
                            AddAliases(join.SecondTableReference, OuterJoinPredicateCollapseKind.LeftOuterJoin, new JoinBranch(join, null, false), result);
                            break;

                        case QualifiedJoinType.RightOuter:
                            AddAliases(join.FirstTableReference, OuterJoinPredicateCollapseKind.RightOuterJoin, new JoinBranch(join, null, false), result);
                            break;

                        case QualifiedJoinType.FullOuter:
                            AddAliases(join.FirstTableReference, OuterJoinPredicateCollapseKind.FullOuterJoin, new JoinBranch(null, join, true), result);
                            AddAliases(join.SecondTableReference, OuterJoinPredicateCollapseKind.FullOuterJoin, new JoinBranch(null, join, false), result);
                            break;
                    }
                }
            }

            return result;
        }

        private static void AddAliases(
            TableReference branch,
            OuterJoinPredicateCollapseKind kind,
            JoinBranch joinBranch,
            Dictionary<string, AliasNullSide> result)
        {
            switch (branch)
            {
                case NamedTableReference named:
                    var alias = AliasKey(named);
                    result.TryAdd(alias, new AliasNullSide(kind, SchemaObjectNameHelper.Qualify(named.SchemaObject), joinBranch.FullJoin, joinBranch.IsFirstBranch, joinBranch.OuterJoin));
                    break;

                case TableReferenceWithAlias { Alias.Value: { } derivedAlias }:
                    result.TryAdd(derivedAlias, new AliasNullSide(kind, derivedAlias, joinBranch.FullJoin, joinBranch.IsFirstBranch, joinBranch.OuterJoin));
                    break;

                case QualifiedJoin join:
                    AddAliases(join.FirstTableReference, kind, joinBranch, result);
                    AddAliases(join.SecondTableReference, kind, joinBranch, result);
                    break;

                case UnqualifiedJoin unqualified:
                    AddAliases(unqualified.FirstTableReference, kind, joinBranch, result);
                    AddAliases(unqualified.SecondTableReference, kind, joinBranch, result);
                    break;

                case JoinParenthesisTableReference parenthesis:
                    AddAliases(parenthesis.Join, kind, joinBranch, result);
                    break;
            }
        }

        private readonly record struct JoinBranch(QualifiedJoin? OuterJoin, QualifiedJoin? FullJoin, bool IsFirstBranch);

        private static string AliasKey(NamedTableReference named) =>
            named.Alias?.Value ?? named.SchemaObject.BaseIdentifier.Value;

        private readonly record struct AliasNullSide(OuterJoinPredicateCollapseKind Kind, string TableQualifiedName, QualifiedJoin? FullJoin, bool IsFirstBranch, QualifiedJoin? OuterJoin);
    }
}
