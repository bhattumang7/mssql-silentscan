using Microsoft.SqlServer.TransactSql.ScriptDom;
using SilentScan.Core.Catalog;
using SilentScan.Core.Optimizer.Ir;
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

    private const int MostParameters = 1000;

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

        if (NamesAnIndexInAHint(statement)
            || CallsAFunctionThatEndsTheTextDecode(statement)
            || HasMoreLiteralsThanParameters(statement)
            || ReadsFromSeveralTables(statement))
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

    public static bool ForcedParameterizes(TSqlStatement statement, ScalarExpression matched)
    {
        if (statement is not SelectStatement { OptimizerHints.Count: 0 } || SitsWhereForcedKeepsLiterals(statement, matched))
        {
            return false;
        }

        var finder = new ForcedParameterFinder();
        matched.Accept(finder);
        return finder.Found;
    }

    private static bool IsConstantOnly(ScalarExpression expression) => expression switch
    {
        Literal => true,
        ParenthesisExpression parenthesis => IsConstantOnly(parenthesis.Expression),
        UnaryExpression unary => IsConstantOnly(unary.Expression),
        BinaryExpression binary => IsConstantOnly(binary.FirstExpression) && IsConstantOnly(binary.SecondExpression),
        CastCall cast => IsConstantOnly(cast.Parameter),
        ConvertCall convert => IsConstantOnly(convert.Parameter),
        FunctionCall { CallTarget: null, OverClause: null } call => call.Parameters.All(IsConstantOnly),
        _ => false,
    };

    private static bool IsRevertingOperator(BinaryExpressionType type) => type is BinaryExpressionType.Add or BinaryExpressionType.Subtract
        or BinaryExpressionType.Multiply or BinaryExpressionType.Divide or BinaryExpressionType.Modulo;

    private static bool NamesAnIndexInAHint(TSqlStatement statement)
    {
        var finder = new IndexHintFinder();
        statement.Accept(finder);
        return finder.Found;
    }

    private static bool CallsAFunctionThatEndsTheTextDecode(TSqlStatement statement)
    {
        var finder = new UndecodedFunctionFinder();
        statement.Accept(finder);
        return finder.Found;
    }

    private static bool HasMoreLiteralsThanParameters(TSqlStatement statement)
    {
        var counter = new WhereLiteralCounter();
        statement.Accept(counter);
        return counter.Count > MostParameters;
    }

    private static bool ReadsFromSeveralTables(TSqlStatement statement)
    {
        var finder = new SeveralTablesFinder();
        statement.Accept(finder);
        return finder.Found;
    }

    private static bool SitsWhereForcedKeepsLiterals(TSqlStatement statement, ScalarExpression matched)
    {
        var finder = new LiteralKeepingClauseFinder();
        statement.Accept(finder);
        return finder.Clauses.Any(clause => clause.StartOffset <= matched.StartOffset
            && matched.StartOffset + matched.FragmentLength <= clause.StartOffset + clause.FragmentLength);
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
        reducedQuery.FromClause.TableReferences.Add(WithoutDecodedHints(table));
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

    private static NamedTableReference WithoutDecodedHints(NamedTableReference table)
    {
        var reduced = new NamedTableReference
        {
            SchemaObject = table.SchemaObject,
            Alias = table.Alias,
            TableSampleClause = table.TableSampleClause,
        };
        foreach (var hint in table.TableHints.Where(hint => !IsDecoded(hint)))
        {
            reduced.TableHints.Add(hint);
        }

        return reduced;
    }

    private static bool IsDecoded(TableHint hint) =>
        hint is ForceSeekTableHint { IndexValue: null }
        || hint.GetType() == typeof(TableHint)
        || hint.HintKind == TableHintKind.SpatialWindowMaxCells;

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

    private static bool IsComputedOperand(ScalarExpression expression) =>
        IsArithmetic(expression, 0) || IsChoice(expression, 0) || IsCall(expression, 0);

    private static bool IsArithmetic(ScalarExpression expression, int depth) => expression switch
    {
        ParenthesisExpression parenthesis => IsArithmetic(parenthesis.Expression, depth),
        BinaryExpression
        {
            BinaryExpressionType: BinaryExpressionType.Add or BinaryExpressionType.Subtract or BinaryExpressionType.Multiply
                or BinaryExpressionType.Divide or BinaryExpressionType.Modulo or BinaryExpressionType.BitwiseAnd
                or BinaryExpressionType.BitwiseOr or BinaryExpressionType.BitwiseXor,
        } binary => IsDecodedValue(binary.FirstExpression, depth) && IsDecodedValue(binary.SecondExpression, depth),
        UnaryExpression { UnaryExpressionType: not UnaryExpressionType.Positive, Expression: not Literal } unary =>
            IsDecodedValue(unary.Expression, depth),
        _ => false,
    };

    private static bool IsDecodedValue(ScalarExpression expression, int depth) => expression switch
    {
        ColumnReferenceExpression => true,
        IntegerLiteral or NumericLiteral or RealLiteral or StringLiteral or MoneyLiteral => true,
        ParenthesisExpression parenthesis => IsDecodedValue(parenthesis.Expression, depth),
        _ => IsArithmetic(expression, depth) || IsChoice(expression, depth) || IsCall(expression, depth),
    };

    private static bool IsCall(ScalarExpression expression, int depth) => expression switch
    {
        ParenthesisExpression parenthesis => IsCall(parenthesis.Expression, depth),
        CastCall cast => IsDecodedValue(cast.Parameter, depth),
        ConvertCall convert => IsDecodedValue(convert.Parameter, depth) && (convert.Style is null || IsDecodedValue(convert.Style, depth)),
        FunctionCall { CallTarget: null, OverClause: null } call =>
            BuiltinRuleTable.Find(call.FunctionName.Value, call.Parameters.Count) is not null
            && call.Parameters.All(parameter => IsDecodedValue(parameter, depth)),
        _ => false,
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

    private sealed class ForcedParameterFinder : TSqlFragmentVisitor
    {
        private const string ChecksumReadingAllArgumentsAsLiterals = "GETCHECKSUM";

        private const string JsonReadKeepingItsArguments = "JSON_VALUE";

        public bool Found { get; private set; }

        public override void ExplicitVisit(SqlDataTypeReference node)
        {
        }

        public override void ExplicitVisit(NullLiteral node)
        {
        }

        public override void ExplicitVisit(OdbcLiteral node)
        {
        }

        public override void Visit(Literal node) => Found = true;

        public override void ExplicitVisit(BinaryExpression node)
        {
            if (!IsRevertingOperator(node.BinaryExpressionType))
            {
                base.ExplicitVisit(node);
                return;
            }

            if (!IsConstantOnly(node.FirstExpression))
            {
                node.FirstExpression.Accept(this);
            }

            if (!IsConstantOnly(node.SecondExpression))
            {
                node.SecondExpression.Accept(this);
            }
        }

        public override void ExplicitVisit(ConvertCall node) => node.Parameter.Accept(this);

        public override void ExplicitVisit(FunctionCall node)
        {
            if (!node.FunctionName.Value.Equals(ChecksumReadingAllArgumentsAsLiterals, StringComparison.OrdinalIgnoreCase)
                && !node.FunctionName.Value.Equals(JsonReadKeepingItsArguments, StringComparison.OrdinalIgnoreCase))
            {
                base.ExplicitVisit(node);
            }
        }
    }

    private sealed class WhereLiteralCounter : TSqlFragmentVisitor
    {
        private int _depth;

        public int Count { get; private set; }

        public override void ExplicitVisit(WhereClause node)
        {
            _depth++;
            base.ExplicitVisit(node);
            _depth--;
        }

        public override void ExplicitVisit(SqlDataTypeReference node)
        {
        }

        public override void ExplicitVisit(NullLiteral node)
        {
        }

        public override void Visit(Literal node)
        {
            if (_depth > 0)
            {
                Count++;
            }
        }
    }

    private sealed class SeveralTablesFinder : TSqlFragmentVisitor
    {
        public bool Found { get; private set; }

        public override void Visit(FromClause node) => Found |= node.TableReferences.Count > 1;
    }

    private sealed class UndecodedFunctionFinder : TSqlFragmentVisitor
    {
        public bool Found { get; private set; }

        public override void Visit(LeftFunctionCall node) => Found = true;

        public override void Visit(RightFunctionCall node) => Found = true;

        public override void Visit(FunctionCall node) =>
            Found |= node.CallTarget is null
                && node.OverClause is null
                && BuiltinRuleTable.Find(node.FunctionName.Value, node.Parameters.Count) is { } entry
                && !BuiltinFlags.DecodesForAutoParameterization(entry.Id);
    }

    private sealed class LiteralKeepingClauseFinder : TSqlFragmentVisitor
    {
        public List<TSqlFragment> Clauses { get; } = [];

        public override void Visit(HavingClause node) => Clauses.Add(node);

        public override void Visit(GroupByClause node) => Clauses.Add(node);

        public override void Visit(TopRowFilter node) => Clauses.Add(node);

        public override void Visit(OffsetClause node) => Clauses.Add(node);

        public override void Visit(SelectScalarExpression node) => Clauses.Add(node);

        public override void Visit(SelectSetVariable node) => Clauses.Add(node);

        public override void Visit(OrderByClause node) => Clauses.Add(node);

        public override void Visit(OutputClause node) => Clauses.Add(node);

        public override void Visit(OutputIntoClause node) => Clauses.Add(node);

        public override void Visit(TableSampleClause node) => Clauses.Add(node);

        public override void Visit(TSEqualCall node) => Clauses.Add(node);

        public override void Visit(BuiltInFunctionTableReference node) => Clauses.Add(node);

        public override void Visit(OpenRowsetTableReference node) => Clauses.Add(node);

        public override void Visit(InternalOpenRowset node) => Clauses.Add(node);

        public override void Visit(BulkOpenRowset node) => Clauses.Add(node);

        public override void Visit(LikePredicate node)
        {
            Clauses.Add(node.SecondExpression);
            if (node.EscapeExpression is { } escape)
            {
                Clauses.Add(escape);
            }
        }
    }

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
