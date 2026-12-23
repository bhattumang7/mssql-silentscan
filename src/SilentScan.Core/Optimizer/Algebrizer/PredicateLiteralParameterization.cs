using Microsoft.SqlServer.TransactSql.ScriptDom;
using SilentScan.Core.Catalog;
using SilentScan.Core.Predicates;

namespace SilentScan.Core.Optimizer.Algebrizer;

internal enum PredicateLiteralFate
{
    Kept = 0,
    Parameterized = 1,
    Unknown = 2,
}

internal static class PredicateLiteralParameterization
{
    private const int DeepestDecodedChoice = 10;

    public static PredicateLiteralFate Decide(TSqlStatement statement, DatabaseCatalog catalog, string? moduleName)
    {
        if (moduleName is not null)
        {
            return PredicateLiteralFate.Kept;
        }

        if (catalog.IsParameterizationForced)
        {
            return PredicateLiteralFate.Unknown;
        }

        if (NamesAnIndexInAHint(statement))
        {
            return PredicateLiteralFate.Kept;
        }

        var finder = new ComparisonFinder();
        statement.Accept(finder);
        if (finder.First is not { } comparison)
        {
            return PredicateLiteralFate.Unknown;
        }

        return Classify(statement, comparison) switch
        {
            ParameterizationOutcome.Plain => PredicateLiteralFate.Kept,
            ParameterizationOutcome.Decoded => PredicateLiteralFate.Parameterized,
            _ => DecodesWithComputedOperands(statement) ? PredicateLiteralFate.Parameterized : PredicateLiteralFate.Unknown,
        };
    }

    public static bool ForcedParameterizes(TSqlStatement statement, ScalarExpression matched) =>
        statement is SelectStatement { OptimizerHints.Count: 0 } && IsParameterizedWhenForced(matched);

    private static bool IsParameterizedWhenForced(ScalarExpression expression) => expression switch
    {
        ParenthesisExpression parenthesis => IsParameterizedWhenForced(parenthesis.Expression),
        IIfCall => true,
        BinaryExpression { BinaryExpressionType: BinaryExpressionType.BitwiseAnd } => true,
        _ => false,
    };

    private static bool NamesAnIndexInAHint(TSqlStatement statement)
    {
        var finder = new IndexHintFinder();
        statement.Accept(finder);
        return finder.Found;
    }

    private static ParameterizationOutcome Classify(TSqlStatement statement, TSqlFragment comparison)
    {
        var batch = new TSqlBatch();
        batch.Statements.Add(statement);
        return StatementParameterization.Analyze(batch).TryGet(comparison, out var placement)
            ? placement.Outcome
            : ParameterizationOutcome.NotModelled;
    }

    private static bool DecodesWithComputedOperands(TSqlStatement statement)
    {
        if (statement is not SelectStatement
            {
                QueryExpression: QuerySpecification
                {
                    FromClause.TableReferences: [NamedTableReference table],
                    WhereClause.SearchCondition: { } condition,
                } query,
            } select
            || select.OptimizerHints.Count > 0
            || select.WithCtesAndXmlNamespaces is not null
            || select.Into is not null
            || query.TopRowFilter is not null
            || query.UniqueRowFilter == UniqueRowFilter.Distinct
            || query.GroupByClause is not null
            || query.HavingClause is not null
            || query.OffsetClause is not null)
        {
            return false;
        }

        var marker = new BooleanComparisonExpression
        {
            ComparisonType = BooleanComparisonType.Equals,
            FirstExpression = Placeholder(),
            SecondExpression = new IntegerLiteral { Value = "1" },
        };
        var reducedQuery = new QuerySpecification
        {
            FromClause = new FromClause(),
            ForClause = query.ForClause,
            OrderByClause = query.OrderByClause,
            WhereClause = new WhereClause
            {
                SearchCondition = new BooleanBinaryExpression
                {
                    BinaryExpressionType = BooleanBinaryExpressionType.And,
                    FirstExpression = Reduce(condition),
                    SecondExpression = marker,
                },
            },
        };
        reducedQuery.FromClause.TableReferences.Add(WithoutForceSeek(table));
        foreach (var element in query.SelectElements)
        {
            reducedQuery.SelectElements.Add(element is SelectScalarExpression scalar && IsComputedOperand(scalar.Expression)
                ? new SelectScalarExpression { Expression = Placeholder() }
                : element);
        }

        return Classify(new SelectStatement { QueryExpression = reducedQuery }, marker) == ParameterizationOutcome.Decoded;
    }

    private static ColumnReferenceExpression Placeholder()
    {
        var name = new MultiPartIdentifier();
        name.Identifiers.Add(new Identifier { Value = "c" });
        return new ColumnReferenceExpression { MultiPartIdentifier = name };
    }

    private static NamedTableReference WithoutForceSeek(NamedTableReference table)
    {
        var reduced = new NamedTableReference
        {
            SchemaObject = table.SchemaObject,
            Alias = table.Alias,
            TableSampleClause = table.TableSampleClause,
        };
        foreach (var hint in table.TableHints.Where(hint => hint is not ForceSeekTableHint { IndexValue: null }))
        {
            reduced.TableHints.Add(hint);
        }

        return reduced;
    }

    private static BooleanExpression Reduce(BooleanExpression condition) => condition switch
    {
        BooleanBinaryExpression binary => new BooleanBinaryExpression
        {
            BinaryExpressionType = binary.BinaryExpressionType,
            FirstExpression = Reduce(binary.FirstExpression),
            SecondExpression = Reduce(binary.SecondExpression),
        },
        BooleanNotExpression not => new BooleanNotExpression { Expression = Reduce(not.Expression) },
        BooleanParenthesisExpression parenthesis => new BooleanParenthesisExpression { Expression = Reduce(parenthesis.Expression) },
        BooleanComparisonExpression comparison => new BooleanComparisonExpression
        {
            ComparisonType = comparison.ComparisonType,
            FirstExpression = ReduceOperand(comparison.FirstExpression),
            SecondExpression = ReduceOperand(comparison.SecondExpression),
        },
        BooleanTernaryExpression between => new BooleanTernaryExpression
        {
            TernaryExpressionType = between.TernaryExpressionType,
            FirstExpression = ReduceOperand(between.FirstExpression),
            SecondExpression = ReduceOperand(between.SecondExpression),
            ThirdExpression = ReduceOperand(between.ThirdExpression),
        },
        _ => condition,
    };

    private static ScalarExpression ReduceOperand(ScalarExpression operand) => IsComputedOperand(operand) ? Placeholder() : operand;

    private static bool IsComputedOperand(ScalarExpression expression) => IsArithmetic(expression, 0) || IsChoice(expression, 0);

    private static bool IsArithmetic(ScalarExpression expression, int depth) => expression switch
    {
        ParenthesisExpression parenthesis => IsArithmetic(parenthesis.Expression, depth),
        BinaryExpression
        {
            BinaryExpressionType: BinaryExpressionType.Add or BinaryExpressionType.Subtract or BinaryExpressionType.Multiply
                or BinaryExpressionType.Divide or BinaryExpressionType.Modulo or BinaryExpressionType.BitwiseAnd,
        } binary => IsDecodedValue(binary.FirstExpression, depth) && IsDecodedValue(binary.SecondExpression, depth),
        _ => false,
    };

    private static bool IsDecodedValue(ScalarExpression expression, int depth) => expression switch
    {
        ColumnReferenceExpression => true,
        IntegerLiteral or NumericLiteral or RealLiteral or StringLiteral or MoneyLiteral => true,
        ParenthesisExpression parenthesis => IsDecodedValue(parenthesis.Expression, depth),
        _ => IsArithmetic(expression, depth) || IsChoice(expression, depth),
    };

    private static bool IsChoice(ScalarExpression expression, int depth) => depth < DeepestDecodedChoice && expression switch
    {
        ParenthesisExpression parenthesis => IsChoice(parenthesis.Expression, depth),
        IIfCall choice => IsDecodedCondition(choice.Predicate, depth + 1)
            && IsDecodedValue(choice.ThenExpression, depth + 1)
            && IsDecodedValue(choice.ElseExpression, depth + 1),
        SearchedCaseExpression searched => searched.WhenClauses.All(clause =>
                IsDecodedCondition(clause.WhenExpression, depth + 1) && IsDecodedValue(clause.ThenExpression, depth + 1))
            && (searched.ElseExpression is null || IsDecodedValue(searched.ElseExpression, depth + 1)),
        SimpleCaseExpression simple => IsDecodedValue(simple.InputExpression, depth + 1)
            && simple.WhenClauses.All(clause =>
                IsDecodedValue(clause.WhenExpression, depth + 1) && IsDecodedValue(clause.ThenExpression, depth + 1))
            && (simple.ElseExpression is null || IsDecodedValue(simple.ElseExpression, depth + 1)),
        _ => false,
    };

    private static bool IsDecodedCondition(BooleanExpression condition, int depth) => condition switch
    {
        BooleanParenthesisExpression parenthesis => IsDecodedCondition(parenthesis.Expression, depth),
        BooleanComparisonExpression comparison => IsDecodedValue(comparison.FirstExpression, depth)
            && IsDecodedValue(comparison.SecondExpression, depth)
            && !(comparison.FirstExpression is Literal && comparison.SecondExpression is Literal),
        _ => false,
    };

    private sealed class IndexHintFinder : TSqlFragmentVisitor
    {
        public bool Found { get; private set; }

        public override void Visit(IndexTableHint node) => Found = true;

        public override void Visit(ForceSeekTableHint node) => Found |= node.IndexValue is not null;
    }

    private sealed class ComparisonFinder : TSqlFragmentVisitor
    {
        public TSqlFragment? First { get; private set; }

        public override void Visit(BooleanComparisonExpression node) => First ??= node;

        public override void Visit(BooleanTernaryExpression node) => First ??= node;

        public override void Visit(InPredicate node) => First ??= node;

        public override void Visit(LikePredicate node) => First ??= node;
    }
}
