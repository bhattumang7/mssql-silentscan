using System.Globalization;
using Microsoft.SqlServer.TransactSql.ScriptDom;
using SilentScan.Core.Optimizer.Ir;
using SilentScan.Core.Optimizer.Ir.Operators;
using SilentScan.Core.TypeInference;

namespace SilentScan.Core.Optimizer.Algebrizer;

public sealed class QueryTreeBuilder(BindSession session, object arena)
{
    private const byte CoercibleLabel = 1;

    private const byte UntypedCode = 0x1f;

    private const byte NullTag = 0xff;

    public BoundExpression Build(SelectStatement statement)
    {
        ArgumentNullException.ThrowIfNull(statement);
        Refuse(statement.WithCtesAndXmlNamespaces, "common table expressions");
        Refuse(statement.Into, "SELECT INTO");
        Refuse(statement.OptimizerHints.Count > 0 ? statement.OptimizerHints : null, "query hints");
        Refuse(statement.ComputeClauses.Count > 0 ? statement.ComputeClauses : null, "COMPUTE");
        return new BoundExpression(new SelectQueryOperator(arena, Line(statement)), Query(statement.QueryExpression));
    }

    private static void Refuse(object? clause, string name)
    {
        if (clause is not null)
        {
            throw new NotSupportedException(name);
        }
    }

    private static uint Line(TSqlFragment fragment) => (uint)Math.Max(fragment.StartLine, 0);

    private BoundExpression Query(QueryExpression expression)
    {
        if (expression is QueryParenthesisExpression { OrderByClause: null, OffsetClause: null, ForClause: null } parenthesis)
        {
            return Query(parenthesis.QueryExpression);
        }

        if (expression is BinaryQueryExpression { OrderByClause: null, OffsetClause: null, ForClause: null } binary)
        {
            var kind = binary.BinaryQueryExpressionType switch
            {
                BinaryQueryExpressionType.Union => binary.All ? BoundSetKind.UnionAll : BoundSetKind.Union,
                BinaryQueryExpressionType.Intersect => BoundSetKind.Intersect,
                _ => BoundSetKind.Except,
            };
            return new BoundExpression(
                new SetOperator(arena, kind, Line(binary)),
                Query(binary.FirstQueryExpression),
                Query(binary.SecondQueryExpression));
        }

        if (expression is not QuerySpecification specification)
        {
            throw new NotSupportedException(expression.GetType().Name);
        }

        Refuse(specification.ForClause, "FOR clause");
        Refuse(specification.WindowClause, "WINDOW clause");
        Refuse(specification.OrderByClause, "ORDER BY");
        Refuse(specification.OffsetClause, "OFFSET");
        var input = From(specification);
        if (specification.WhereClause is { } where)
        {
            input = new BoundExpression(new SelectOperator(arena, false, Line(where)), input, Condition(where.SearchCondition));
        }

        if (specification.GroupByClause is { } grouping)
        {
            if (grouping.All || grouping.GroupByOption != GroupByOption.None)
            {
                throw new NotSupportedException("GROUP BY ALL, ROLLUP or CUBE");
            }

            BoundExpression?[] columns = [.. grouping.GroupingSpecifications.Select(item => item is ExpressionGroupingSpecification single
                ? Scalar(single.Expression)
                : throw new NotSupportedException(item.GetType().Name))];
            input = new BoundExpression(
                new GroupByOperator(arena, BoundClassCode.GroupBy, Line(grouping)),
                input,
                new BoundExpression(new ElementListOperator(arena, Line(grouping)), columns));
        }

        if (specification.HavingClause is { } having)
        {
            if (specification.GroupByClause is null)
            {
                throw new NotSupportedException("HAVING without GROUP BY");
            }

            input = new BoundExpression(new SelectOperator(arena, true, Line(having)), input, Condition(having.SearchCondition));
        }

        if (specification.TopRowFilter is { } top && (top.Percent || top.WithTies || top.Expression is not (IntegerLiteral or ParenthesisExpression { Expression: IntegerLiteral })))
        {
            throw new NotSupportedException("TOP with PERCENT, WITH TIES or an expression");
        }

        BoundExpression?[] elements = [.. specification.SelectElements.Select(Element)];
        var operation = new QuerySpecificationOperator(arena, Line(specification))
        {
            Distinct = specification.UniqueRowFilter == UniqueRowFilter.Distinct,
            HasTop = specification.TopRowFilter is not null,
        };
        return new BoundExpression(operation, input, new BoundExpression(new ElementListOperator(arena, Line(specification)), elements));
    }

    private BoundExpression From(QuerySpecification specification)
    {
        if (specification.FromClause is not { } from)
        {
            throw new NotSupportedException("SELECT without FROM");
        }

        BoundExpression?[] tables = [.. from.TableReferences.Select(Table)];
        return new BoundExpression(new FromListOperator(arena, Line(from)), tables);
    }

    private BoundExpression Table(TableReference reference) => reference switch
    {
        NamedTableReference named => Get(named),
        QueryDerivedTable derived => Derived(derived),
        QualifiedJoin join => Join(join),
        UnqualifiedJoin { UnqualifiedJoinType: UnqualifiedJoinType.CrossJoin } cross => new BoundExpression(
            new JoinOperator(arena, BoundJoinType.Inner, Line(cross)), Table(cross.FirstTableReference), Table(cross.SecondTableReference), null),
        UnqualifiedJoin apply => new BoundExpression(
            new ApplyOperator(arena, apply.UnqualifiedJoinType == UnqualifiedJoinType.OuterApply ? BoundJoinType.LeftOuter : BoundJoinType.Inner, Line(apply)),
            Table(apply.FirstTableReference),
            Table(apply.SecondTableReference)),
        JoinParenthesisTableReference parenthesis => Table(parenthesis.Join),
        _ => throw new NotSupportedException(reference.GetType().Name),
    };

    private BoundExpression Derived(QueryDerivedTable derived)
    {
        var name = derived.Alias?.Value ?? throw new NotSupportedException("derived table without a name");
        string[]? columns = derived.Columns.Count > 0 ? [.. derived.Columns.Select(column => column.Value)] : null;
        return new BoundExpression(new DerivedTableOperator(arena, name, columns, Line(derived)), Query(derived.QueryExpression));
    }

    private BoundExpression Join(QualifiedJoin join)
    {
        if (join.JoinHint != JoinHint.None)
        {
            throw new NotSupportedException("join hint");
        }

        var type = join.QualifiedJoinType switch
        {
            QualifiedJoinType.LeftOuter => BoundJoinType.LeftOuter,
            QualifiedJoinType.RightOuter => BoundJoinType.RightOuter,
            QualifiedJoinType.FullOuter => BoundJoinType.FullOuter,
            _ => BoundJoinType.Inner,
        };
        return new BoundExpression(
            new JoinOperator(arena, type, Line(join)),
            Table(join.FirstTableReference),
            Table(join.SecondTableReference),
            Condition(join.SearchCondition));
    }

    private BoundExpression Get(NamedTableReference named)
    {
        if (named.TableHints.Count > 0 || named.TableSampleClause is not null || named.TemporalClause is not null)
        {
            throw new NotSupportedException("table hints, TABLESAMPLE or FOR SYSTEM_TIME");
        }

        var schemaObject = named.SchemaObject;
        var parts = schemaObject.Identifiers.Count;
        if (schemaObject.ServerIdentifier is not null || schemaObject.DatabaseIdentifier is not null)
        {
            throw new NotSupportedException("database qualified table name");
        }

        var name = new ObjectNameParts(null, null, schemaObject.SchemaIdentifier?.Value, schemaObject.BaseIdentifier.Value, parts);
        var correlation = named.Alias is { } alias ? new ObjectNameParts(null, null, null, alias.Value, 1) : null;
        var qualified = $"{schemaObject.SchemaIdentifier?.Value ?? "dbo"}.{schemaObject.BaseIdentifier.Value}";
        return new BoundExpression(new GetOperator(arena, name, correlation, qualified, Line(named)));
    }

    private BoundExpression Element(SelectElement element)
    {
        if (element is SelectStarExpression star)
        {
            string[] prefix = star.Qualifier is { } qualifier ? [.. qualifier.Identifiers.Select(part => part.Value)] : [];
            return new BoundExpression(new StarElementOperator(arena, Line(star), prefix));
        }

        if (element is not SelectScalarExpression scalar)
        {
            throw new NotSupportedException(element.GetType().Name);
        }

        var alias = scalar.ColumnName?.Value;
        var name = alias ?? (scalar.Expression is ColumnReferenceExpression column ? column.MultiPartIdentifier?.Identifiers[^1].Value : null) ?? string.Empty;
        var value = new ComputedValueReference(name, 0, alias is not null);
        return new BoundExpression(new SelectElementOperator(arena, Line(scalar), value), Scalar(scalar.Expression));
    }

    private BoundExpression Condition(BooleanExpression condition) => condition switch
    {
        BooleanComparisonExpression comparison => new BoundExpression(
            new BoundComparison(arena, ComparisonKind(comparison.ComparisonType)),
            Scalar(comparison.FirstExpression),
            Scalar(comparison.SecondExpression)),
        BooleanBinaryExpression binary => new BoundExpression(
            new BoundLogical(arena, binary.BinaryExpressionType == BooleanBinaryExpressionType.And ? BoundLogical.AndKind : BoundLogical.OrKind),
            Condition(binary.FirstExpression),
            Condition(binary.SecondExpression)),
        BooleanNotExpression negation => new BoundExpression(new BoundLogical(arena, BoundLogical.NotKind), Condition(negation.Expression)),
        BooleanParenthesisExpression parenthesis => Condition(parenthesis.Expression),
        _ => throw new NotSupportedException(condition.GetType().Name),
    };

    private static int ComparisonKind(BooleanComparisonType type) => type switch
    {
        BooleanComparisonType.Equals => OperatorTypeCallbacks.EqualKind,
        BooleanComparisonType.NotEqualToBrackets or BooleanComparisonType.NotEqualToExclamation => OperatorTypeCallbacks.NotEqualKind,
        BooleanComparisonType.LessThan => BoundComparison.LessKind,
        BooleanComparisonType.LessThanOrEqualTo => BoundComparison.LessOrEqualKind,
        BooleanComparisonType.GreaterThan => BoundComparison.GreaterKind,
        BooleanComparisonType.GreaterThanOrEqualTo => BoundComparison.GreaterOrEqualKind,
        _ => throw new NotSupportedException($"comparison {type}"),
    };

    internal BoundExpression Scalar(ScalarExpression expression)
    {
        switch (expression)
        {
            case ParenthesisExpression parenthesis:
                return Scalar(parenthesis.Expression);
            case ColumnReferenceExpression { ColumnType: ColumnType.Regular, Collation: null, MultiPartIdentifier: { } identifier }:
                string[] parts = [.. identifier.Identifiers.Select(part => part.Value)];
                return new BoundExpression(new IdentifierOperator(arena, BoundOperator.EmptyType, Line(expression), new MultiPartValueReference(parts[^1], 0, parts)));
            case IntegerLiteral or NumericLiteral or StringLiteral or NullLiteral:
                return Literal((Literal)expression);
            case FunctionCall { CallTarget: null, OverClause: null } call when AggregateKinds.Of(call.FunctionName.Value.ToUpperInvariant()) is { } kind:
                return Aggregate(call, kind);
            default:
                throw new NotSupportedException(expression.GetType().Name);
        }
    }

    private BoundExpression Aggregate(FunctionCall call, int kind)
    {
        if (kind == AggregateKinds.StringAggregate || call.Parameters.Count != 1)
        {
            throw new NotSupportedException($"arguments of aggregate {call.FunctionName.Value.ToUpperInvariant()}");
        }

        var argument = call.Parameters[0] is ColumnReferenceExpression { ColumnType: ColumnType.Wildcard }
            ? BuiltinArguments.IntConstant(arena, 0)
            : Scalar(call.Parameters[0]);
        return new BoundExpression(new BoundAggregate(arena, kind, call.UniqueRowFilter == UniqueRowFilter.Distinct), argument);
    }

    private BoundExpression Literal(Literal literal)
    {
        if (literal.Collation is not null)
        {
            throw new NotSupportedException("COLLATE on a literal");
        }

        if (literal is NullLiteral)
        {
            return new BoundExpression(new BoundConstant(arena, TypeInfoConstruction.Init(UntypedCode), new RuleConstant(false, true, 0, NullTag), CoercibleLabel));
        }

        var type = LiteralTypeResolver.Resolve(literal) ?? throw new NotSupportedException($"type of {literal.GetType().Name}");
        object value = literal switch
        {
            IntegerLiteral whole when long.TryParse(whole.Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed) => parsed,
            NumericLiteral numeric when decimal.TryParse(numeric.Value, NumberStyles.Number, CultureInfo.InvariantCulture, out var parsed) => parsed,
            _ => literal.Value,
        };
        return Constant(type, value, 0);
    }

    private BoundExpression Constant(SqlType type, object value, byte tag)
    {
        var collation = type.Collation?.Name ?? session.Collations.DatabaseCollationName;
        if (type.IsStringFamily && !CollationWords.TryGet(collation, out _))
        {
            throw new NotSupportedException($"collation word of {collation}");
        }

        var operand = SqlTypeInfo.ToOperandType(type, collation, false) ?? throw new NotSupportedException($"not read: typing of a {type.Category} operand");
        if (value is decimal)
        {
            operand = operand with { Xvt = TdsTypeCode.Numeric };
        }

        var number = value is long whole and >= int.MinValue and <= int.MaxValue ? (int)whole : value as int? ?? 0;
        var bytes = value is string held ? held.Length * (type.IsUnicodeString ? 2 : 1) : 0;
        var constant = new RuleConstant(false, false, number, tag, Convert.ToString(value, CultureInfo.InvariantCulture), bytes);
        return new BoundExpression(new BoundConstant(arena, operand, constant, CoercibleLabel));
    }
}
