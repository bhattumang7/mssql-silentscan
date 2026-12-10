using Microsoft.SqlServer.TransactSql.ScriptDom;
using SilentScan.Core.Catalog;
using SilentScan.Core.Lineage;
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
            SetOptionByStatementResolver.ResolveFinal(fragment, SetOptions.AnsiNulls, setting: false).MaySet);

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
        bool scriptTurnsAnsiNullsOff) : IModuleRule
    {
        private bool _concatNullYieldsNullOff;

        private bool _ansiNullsOff;

        private readonly List<(OuterJoinPredicateCollapseFinding Finding, AliasNullSide Side)> _hits = [];

        public List<OuterJoinPredicateCollapseFinding> Findings { get; } = [];

        public void OnEnterSelectStatementScope(SelectStatement node, ModuleWalker walker) => UpdateCurrentState(node);

        public void OnEnterInsertStatementScope(InsertStatement node, ModuleWalker walker) => UpdateCurrentState(node);

        public void OnEnterQuerySpecificationScope(QuerySpecification node, ScopeChain scopeChain, ModuleWalker walker) =>
            Inspect(node.FromClause, node.WhereClause, walker);

        public void OnEnterUpdateStatementScope(UpdateStatement node, ScopeChain scopeChain, ModuleWalker walker)
        {
            UpdateCurrentState(node);
            Inspect(node.UpdateSpecification.FromClause, node.UpdateSpecification.WhereClause, walker);
        }

        public void OnEnterDeleteStatementScope(DeleteStatement node, ScopeChain scopeChain, ModuleWalker walker)
        {
            UpdateCurrentState(node);
            Inspect(node.DeleteSpecification.FromClause, node.DeleteSpecification.WhereClause, walker);
        }

        private void UpdateCurrentState(TSqlStatement statement) =>
            _concatNullYieldsNullOff = concatNullYieldsNullOffByStatement.GetValueOrDefault(statement);

        private void Inspect(FromClause? fromClause, WhereClause? whereClause, ModuleWalker walker)
        {
            _ansiNullsOff = walker.RunsWithAnsiNullsOff(scriptTurnsAnsiNullsOff);

            if (fromClause is null || whereClause?.SearchCondition is not { } searchCondition)
            {
                return;
            }

            var nullSupplyingAliases = CollectNullSupplyingAliases(fromClause, catalog.IdentifierComparer);
            if (nullSupplyingAliases.Count == 0)
            {
                return;
            }

            _hits.Clear();
            foreach (var conjunct in PredicateTreeWalker.FlattenAnd(searchCondition))
            {
                InspectConjunct(conjunct, nullSupplyingAliases);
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

        private void InspectConjunct(BooleanExpression conjunct, Dictionary<string, AliasNullSide> nullSupplyingAliases)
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
                    InspectNegatedConjunct(not.Expression, nullSupplyingAliases);
                    return;

                case BooleanComparisonExpression cmp when !CanMatchNull(cmp):
                    InspectOperand(cmp.FirstExpression, nullSupplyingAliases);
                    InspectOperand(cmp.SecondExpression, nullSupplyingAliases);
                    break;

                case BooleanTernaryExpression between:
                    InspectOperand(between.FirstExpression, nullSupplyingAliases);
                    if (between.TernaryExpressionType == BooleanTernaryExpressionType.Between)
                    {
                        InspectOperand(between.SecondExpression, nullSupplyingAliases);
                        InspectOperand(between.ThirdExpression, nullSupplyingAliases);
                    }
                    break;

                case DistinctPredicate distinct:
                    InspectDistinctPredicate(distinct, negated: false, nullSupplyingAliases);
                    break;

                case InPredicate inPredicate when !KeepsNull(inPredicate, negated: false):
                    InspectOperand(inPredicate.Expression, nullSupplyingAliases);
                    break;

                case LikePredicate like:
                    InspectOperand(like.FirstExpression, nullSupplyingAliases);
                    InspectOperand(like.SecondExpression, nullSupplyingAliases);
                    break;

                case BooleanIsNullExpression { IsNot: true } isNotNull:
                    InspectOperand(isNotNull.Expression, nullSupplyingAliases);
                    break;
            }
        }

        private void InspectNegatedConjunct(BooleanExpression negated, Dictionary<string, AliasNullSide> nullSupplyingAliases)
        {
            while (negated is BooleanParenthesisExpression paren)
            {
                negated = paren.Expression;
            }

            switch (negated)
            {
                case BooleanComparisonExpression cmp when !CanMatchNull(cmp):
                    InspectOperand(cmp.FirstExpression, nullSupplyingAliases);
                    InspectOperand(cmp.SecondExpression, nullSupplyingAliases);
                    break;
                case BooleanIsNullExpression { IsNot: false } isNull:
                    InspectOperand(isNull.Expression, nullSupplyingAliases);
                    break;
                case DistinctPredicate distinct:
                    InspectDistinctPredicate(distinct, negated: true, nullSupplyingAliases);
                    break;
                case BooleanNotExpression innerNot:
                    InspectConjunct(innerNot.Expression, nullSupplyingAliases);
                    break;
                case InPredicate inPredicate when !KeepsNull(inPredicate, negated: true):
                    InspectOperand(inPredicate.Expression, nullSupplyingAliases);
                    break;
                case LikePredicate like:
                    InspectOperand(like.FirstExpression, nullSupplyingAliases);
                    InspectOperand(like.SecondExpression, nullSupplyingAliases);
                    break;
                case BooleanTernaryExpression between:
                    InspectOperand(between.FirstExpression, nullSupplyingAliases);
                    if (between.TernaryExpressionType == BooleanTernaryExpressionType.NotBetween)
                    {
                        InspectOperand(between.SecondExpression, nullSupplyingAliases);
                        InspectOperand(between.ThirdExpression, nullSupplyingAliases);
                    }
                    break;
            }
        }

        private void InspectDistinctPredicate(
            DistinctPredicate distinct,
            bool negated,
            Dictionary<string, AliasNullSide> nullSupplyingAliases)
        {
            var effectiveIsNot = distinct.IsNot != negated;
            if (effectiveIsNot)
            {
                if (IsNonNullLiteral(distinct.SecondExpression))
                {
                    InspectOperand(distinct.FirstExpression, nullSupplyingAliases);
                }
                else if (IsNonNullLiteral(distinct.FirstExpression))
                {
                    InspectOperand(distinct.SecondExpression, nullSupplyingAliases);
                }
            }
            else
            {
                if (IsNullLiteral(distinct.SecondExpression))
                {
                    InspectOperand(distinct.FirstExpression, nullSupplyingAliases);
                }
                else if (IsNullLiteral(distinct.FirstExpression))
                {
                    InspectOperand(distinct.SecondExpression, nullSupplyingAliases);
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

        private void InspectOperand(ScalarExpression operand, Dictionary<string, AliasNullSide> nullSupplyingAliases)
        {
            switch (operand)
            {
                case ParenthesisExpression parenthesis:
                    InspectOperand(parenthesis.Expression, nullSupplyingAliases);
                    return;
                case UnaryExpression { UnaryExpressionType: UnaryExpressionType.Negative } unary:
                    InspectOperand(unary.Expression, nullSupplyingAliases);
                    return;
                case CastCall cast:
                    InspectOperand(cast.Parameter, nullSupplyingAliases);
                    return;
                case ConvertCall convert:
                    InspectOperand(convert.Parameter, nullSupplyingAliases);
                    return;
                case BinaryExpression { BinaryExpressionType: BinaryExpressionType.Add } when _concatNullYieldsNullOff:
                    return;
                case BinaryExpression binary:
                    InspectOperand(binary.FirstExpression, nullSupplyingAliases);
                    InspectOperand(binary.SecondExpression, nullSupplyingAliases);
                    return;
                case ColumnReferenceExpression { MultiPartIdentifier.Identifiers: { Count: >= 2 } ids } columnRef:
                    var qualifier = ids[^2].Value;
                    if (!nullSupplyingAliases.TryGetValue(qualifier, out var side))
                    {
                        return;
                    }

                    _hits.Add((
                        new OuterJoinPredicateCollapseFinding(
                            side.Kind,
                            side.TableQualifiedName,
                            ids[^1].Value,
                            sourcePath,
                            columnRef.StartLine,
                            columnRef.StartColumn),
                        side));
                    return;
            }
        }

        private static Dictionary<string, AliasNullSide> CollectNullSupplyingAliases(FromClause fromClause, StringComparer identifierComparer)
        {
            var result = new Dictionary<string, AliasNullSide>(identifierComparer);
            foreach (var top in fromClause.TableReferences)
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
            foreach (var named in PredicateTreeWalker.FlattenNamedTables(branch))
            {
                var alias = AliasKey(named);
                if (!result.ContainsKey(alias))
                {
                    result.Add(alias, new AliasNullSide(kind, SchemaObjectNameHelper.Qualify(named.SchemaObject), joinBranch.FullJoin, joinBranch.IsFirstBranch, joinBranch.OuterJoin));
                }
            }
        }

        private readonly record struct JoinBranch(QualifiedJoin? OuterJoin, QualifiedJoin? FullJoin, bool IsFirstBranch);

        private static string AliasKey(NamedTableReference named) =>
            named.Alias?.Value ?? named.SchemaObject.BaseIdentifier.Value;

        private readonly record struct AliasNullSide(OuterJoinPredicateCollapseKind Kind, string TableQualifiedName, QualifiedJoin? FullJoin, bool IsFirstBranch, QualifiedJoin? OuterJoin);
    }
}
