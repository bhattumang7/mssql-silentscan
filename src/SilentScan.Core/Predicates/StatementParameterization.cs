using Microsoft.SqlServer.TransactSql.ScriptDom;

namespace SilentScan.Core.Predicates;

public enum ParameterizationOutcome
{
    NotModelled = 0,
    Decoded = 1,
    Plain = 2,
}

public readonly record struct StatementPlacement(int Batch, int Statement, ParameterizationOutcome Outcome);

public sealed class StatementParameterization
{
    private readonly Dictionary<TSqlFragment, StatementPlacement> _placements = new(ReferenceEqualityComparer.Instance);

    public static StatementParameterization Analyze(TSqlFragment root)
    {
        var result = new StatementParameterization();
        var visitor = new BatchVisitor(result);
        root.Accept(visitor);
        return result;
    }

    public bool TryGet(TSqlFragment comparison, out StatementPlacement placement) => _placements.TryGetValue(comparison, out placement);

    private void Register(int batch, int statement, ParameterizationOutcome outcome, TSqlStatement root)
    {
        var comparisons = new ComparisonCollector();
        root.Accept(comparisons);
        foreach (var comparison in comparisons.Found)
        {
            _placements[comparison] = new StatementPlacement(batch, statement, outcome);
        }
    }

    private sealed class BatchVisitor(StatementParameterization owner) : TSqlFragmentVisitor
    {
        private int _batch = -1;

        private int _statement;

        public override void ExplicitVisit(TSqlBatch node)
        {
            _batch++;
            _statement = 0;
            foreach (var statement in node.Statements)
            {
                VisitStatement(statement);
            }
        }

        private void VisitStatement(TSqlStatement statement)
        {
            switch (statement)
            {
                case SelectStatement or UpdateStatement or DeleteStatement or InsertStatement or MergeStatement:
                    owner.Register(_batch, _statement++, Classify(statement), statement);
                    break;
                default:
                    break;
            }
        }
    }

    private static ParameterizationOutcome Classify(TSqlStatement statement)
    {
        var shape = new ShapeScan();
        statement.Accept(shape);
        if (shape.Plain)
        {
            return ParameterizationOutcome.Plain;
        }

        if (shape.HasNull)
        {
            return ParameterizationOutcome.NotModelled;
        }

        if (!shape.HasLiteral)
        {
            return ParameterizationOutcome.Plain;
        }

        if (shape.Unmodelled)
        {
            return ParameterizationOutcome.NotModelled;
        }

        return statement switch
        {
            SelectStatement select => ClassifySelect(select),
            DeleteStatement delete => ClassifyDelete(delete),
            _ => ParameterizationOutcome.NotModelled,
        };
    }

    private static ParameterizationOutcome ClassifySelect(SelectStatement select)
    {
        if (select.QueryExpression is not QuerySpecification query
            || select.WithCtesAndXmlNamespaces is not null
            || query.ForClause is not null
            || query.FromClause is not { TableReferences: [NamedTableReference table] }
            || !HasAcceptableHints(table)
            || !query.SelectElements.All(IsColumnOrStar)
            || query.OrderByClause is { } order && !order.OrderByElements.All(element => element.Expression is ColumnReferenceExpression))
        {
            return ParameterizationOutcome.NotModelled;
        }

        return WhereIsModelled(query.WhereClause) ? ParameterizationOutcome.Decoded : ParameterizationOutcome.NotModelled;
    }

    private static ParameterizationOutcome ClassifyDelete(DeleteStatement delete)
    {
        var spec = delete.DeleteSpecification;
        if (delete.WithCtesAndXmlNamespaces is not null
            || spec.FromClause is not null
            || spec.OutputClause is not null
            || spec.OutputIntoClause is not null
            || spec.Target is not NamedTableReference table
            || !HasAcceptableHints(table))
        {
            return ParameterizationOutcome.NotModelled;
        }

        return WhereIsModelled(spec.WhereClause) ? ParameterizationOutcome.Decoded : ParameterizationOutcome.NotModelled;
    }

    private static bool HasAcceptableHints(NamedTableReference table) =>
        table.TableHints.All(hint => hint.HintKind is TableHintKind.NoLock or TableHintKind.HoldLock);

    private static bool IsColumnOrStar(SelectElement element) =>
        element is SelectStarExpression { Qualifier: null }
        || element is SelectScalarExpression { Expression: ColumnReferenceExpression };

    private static bool WhereIsModelled(WhereClause? where) => where?.SearchCondition is { } condition && ConditionIsModelled(condition);

    private static bool ConditionIsModelled(BooleanExpression condition) => condition switch
    {
        BooleanBinaryExpression { BinaryExpressionType: BooleanBinaryExpressionType.And } and => ConditionIsModelled(and.FirstExpression) && ConditionIsModelled(and.SecondExpression),
        BooleanNotExpression not => ConditionIsModelled(not.Expression),
        BooleanParenthesisExpression parenthesis => ConditionIsModelled(parenthesis.Expression),
        BooleanComparisonExpression comparison => IsSimpleComparisonOperand(comparison.FirstExpression) && IsSimpleComparisonOperand(comparison.SecondExpression),
        BooleanTernaryExpression between => IsSimpleOperand(between.FirstExpression) && IsSimpleOperand(between.SecondExpression) && IsSimpleOperand(between.ThirdExpression),
        BooleanIsNullExpression isNull => IsSimpleOperand(isNull.Expression),
        InPredicate { Subquery: null, Values.Count: 1 } single => IsSimpleOperand(single.Expression) && IsSimpleOperand(single.Values[0]),
        _ => false,
    };

    private static bool IsSimpleComparisonOperand(ScalarExpression expression) => expression is NullLiteral || IsSimpleOperand(expression);

    private static bool IsSimpleOperand(ScalarExpression expression) => expression switch
    {
        ColumnReferenceExpression => true,
        VariableReference => true,
        IntegerLiteral or NumericLiteral or StringLiteral or RealLiteral or BinaryLiteral or MoneyLiteral => true,
        UnaryExpression { UnaryExpressionType: UnaryExpressionType.Negative, Expression: IntegerLiteral or NumericLiteral or RealLiteral or MoneyLiteral } => true,
        ParenthesisExpression parenthesis => IsSimpleOperand(parenthesis.Expression),
        _ => false,
    };

    private sealed class ComparisonCollector : TSqlFragmentVisitor
    {
        public List<TSqlFragment> Found { get; } = [];

        public override void ExplicitVisit(BooleanComparisonExpression node)
        {
            Found.Add(node);
            base.ExplicitVisit(node);
        }

        public override void ExplicitVisit(BooleanTernaryExpression node)
        {
            Found.Add(node);
            base.ExplicitVisit(node);
        }

        public override void ExplicitVisit(InPredicate node)
        {
            Found.Add(node);
            base.ExplicitVisit(node);
        }

        public override void ExplicitVisit(LikePredicate node)
        {
            Found.Add(node);
            base.ExplicitVisit(node);
        }
    }

    private sealed class ShapeScan : TSqlFragmentVisitor
    {
        public bool Plain { get; private set; }

        public bool Unmodelled { get; private set; }

        public bool HasLiteral { get; private set; }

        public bool HasNull { get; private set; }

        public override void ExplicitVisit(BooleanBinaryExpression node)
        {
            Plain |= node.BinaryExpressionType == BooleanBinaryExpressionType.Or;
            base.ExplicitVisit(node);
        }

        public override void ExplicitVisit(VariableReference node) => Plain = true;

        public override void ExplicitVisit(ScalarSubquery node) => Plain = true;

        public override void ExplicitVisit(ExistsPredicate node) => Plain = true;

        public override void ExplicitVisit(QueryDerivedTable node) => Plain = true;

        public override void ExplicitVisit(BinaryQueryExpression node) => Plain = true;

        public override void ExplicitVisit(QualifiedJoin node) => Plain = true;

        public override void ExplicitVisit(UnqualifiedJoin node) => Plain = true;

        public override void ExplicitVisit(LikePredicate node) => Plain = true;

        public override void ExplicitVisit(InPredicate node)
        {
            Plain |= node.Subquery is not null || node.Values.Count > 1;
            base.ExplicitVisit(node);
        }

        public override void ExplicitVisit(QuerySpecification node)
        {
            Plain |= node.TopRowFilter is not null
                || node.UniqueRowFilter == UniqueRowFilter.Distinct
                || node.GroupByClause is not null
                || node.HavingClause is not null
                || node.OffsetClause is not null;
            base.ExplicitVisit(node);
        }

        public override void ExplicitVisit(SelectStatement node)
        {
            Plain |= node.OptimizerHints.Count > 0 || node.WithCtesAndXmlNamespaces is not null || node.Into is not null;
            base.ExplicitVisit(node);
        }

        public override void ExplicitVisit(DeleteStatement node)
        {
            Plain |= node.OptimizerHints.Count > 0;
            base.ExplicitVisit(node);
        }

        public override void ExplicitVisit(UpdateStatement node)
        {
            Unmodelled = true;
            base.ExplicitVisit(node);
        }

        public override void ExplicitVisit(InsertStatement node)
        {
            Unmodelled = true;
            base.ExplicitVisit(node);
        }

        public override void ExplicitVisit(MergeStatement node) => Plain = true;

        public override void ExplicitVisit(BooleanComparisonExpression node)
        {
            if (node.FirstExpression is NullLiteral)
            {
                node.SecondExpression.Accept(this);
                return;
            }

            if (node.SecondExpression is NullLiteral)
            {
                node.FirstExpression.Accept(this);
                return;
            }

            var literals = IsLiteral(node.FirstExpression) && IsLiteral(node.SecondExpression);
            Plain |= literals;
            base.ExplicitVisit(node);
        }

        public override void ExplicitVisit(NullLiteral node) => HasNull = true;

        public override void ExplicitVisit(IntegerLiteral node) => HasLiteral = true;

        public override void ExplicitVisit(NumericLiteral node) => HasLiteral = true;

        public override void ExplicitVisit(RealLiteral node) => HasLiteral = true;

        public override void ExplicitVisit(StringLiteral node) => HasLiteral = true;

        public override void ExplicitVisit(BinaryLiteral node) => HasLiteral = true;

        public override void ExplicitVisit(MoneyLiteral node) => HasLiteral = true;

        private static bool IsLiteral(ScalarExpression expression) => expression is Literal or UnaryExpression { Expression: Literal };
    }
}
