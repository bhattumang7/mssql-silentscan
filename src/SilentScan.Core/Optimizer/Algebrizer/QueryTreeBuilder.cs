using Microsoft.SqlServer.TransactSql.ScriptDom;
using SilentScan.Core.Catalog;
using SilentScan.Core.Optimizer.Ir.Operators;
using SilentScan.Core.Optimizer.Ir;
using SilentScan.Core.Rules;
using SilentScan.Core.Parsing;
using SilentScan.Core.TypeInference;
using System.Globalization;

namespace SilentScan.Core.Optimizer.Algebrizer;

public sealed partial class QueryTreeBuilder(BindSession session, object arena, IReadOnlyDictionary<string, SqlType>? variables = null)
{
    private const byte CoercibleLabel = 1;

    private const byte UntypedCode = 0x1f;

    private const byte NullTag = 0xff;

    private const byte ImplicitLabel = 2;

    private const int NegateOperation = 5;

    private const int BitwiseNotOperation = 10;

    private const string CurrentTimestampName = "CURRENTTIMESTAMP";

    public bool InViewOrFunctionDefinition { get; init; }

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

    private BoundExpression Get(NamedTableReference named, HintTarget target = HintTarget.FromClause)
    {
        Refuse(named.TemporalClause, "FOR SYSTEM_TIME");
        var hints = ParsedTableHints.Parse(
            named.TableHints,
            named.TableSampleClause,
            new HintParseContext(target, session.Settings.NativelyCompiledModule, InViewOrFunctionDefinition, Line(named)),
            session);

        var schemaObject = named.SchemaObject;
        var parts = schemaObject.Identifiers.Count;
        if (schemaObject.ServerIdentifier is not null || schemaObject.DatabaseIdentifier is not null)
        {
            throw new NotSupportedException("database qualified table name");
        }

        var name = new ObjectNameParts(null, null, schemaObject.SchemaIdentifier?.Value, schemaObject.BaseIdentifier.Value, parts);
        var correlation = named.Alias is { } alias ? new ObjectNameParts(null, null, null, alias.Value, 1) : null;
        var qualified = $"{schemaObject.SchemaIdentifier?.Value ?? "dbo"}.{schemaObject.BaseIdentifier.Value}";
        return new BoundExpression(new GetOperator(arena, name, correlation, qualified, Line(named)) { Hints = hints });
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
        BooleanIsNullExpression test => NullTest(Scalar(test.Expression), test.IsNot),
        BooleanTernaryExpression between => Between(between),
        InPredicate { Subquery: null } list => InList(list),
        LikePredicate like => Like(like),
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
        if (expression is PrimaryExpression { Collation: not null })
        {
            throw new NotSupportedException("COLLATE clause");
        }

        switch (expression)
        {
            case ParenthesisExpression parenthesis:
                return Scalar(parenthesis.Expression);
            case ColumnReferenceExpression { ColumnType: ColumnType.Regular, Collation: null, MultiPartIdentifier: { } identifier }:
                string[] parts = [.. identifier.Identifiers.Select(part => part.Value)];
                return new BoundExpression(new IdentifierOperator(arena, BoundOperator.EmptyType, Line(expression), new MultiPartValueReference(parts[^1], 0, parts)));
            case IntegerLiteral or NumericLiteral or StringLiteral or NullLiteral:
                return Literal((Literal)expression);
            case VariableReference variable:
                return Variable(variable);
            case UnaryExpression unary:
                return Unary(unary);
            case BinaryExpression binary:
                return UnarySignPrecedence.Apply(binary) is BinaryExpression shaped ? Arithmetic(shaped) : Scalar(UnarySignPrecedence.Apply(binary));
            case SearchedCaseExpression searched:
                return Case(
                    DominantOperator.Case,
                    [.. searched.WhenClauses.Select(branch => Condition(branch.WhenExpression))],
                    [.. searched.WhenClauses.Select(branch => Scalar(branch.ThenExpression)), Otherwise(searched.ElseExpression)]);
            case SimpleCaseExpression simple:
                return Case(
                    DominantOperator.Case,
                    [.. simple.WhenClauses.Select(branch => Equal(simple.InputExpression, branch.WhenExpression))],
                    [.. simple.WhenClauses.Select(branch => Scalar(branch.ThenExpression)), Otherwise(simple.ElseExpression)]);
            case CoalesceExpression coalesce:
                return Case(
                    DominantOperator.Coalesce,
                    [.. coalesce.Expressions.SkipLast(1).Select(argument => NullTest(Scalar(argument), true))],
                    [.. coalesce.Expressions.Select(Scalar)]);
            case NullIfExpression nullIf:
                return Case(DominantOperator.NullIf, [Equal(nullIf.FirstExpression, nullIf.SecondExpression)], [UntypedNull(), Scalar(nullIf.FirstExpression)]);
            case IIfCall choice:
                return Case(DominantOperator.Case, [Condition(choice.Predicate)], [Scalar(choice.ThenExpression), Scalar(choice.ElseExpression)]);
            case CastCall { Collation: null } cast:
                return Conversion(cast.DataType, cast.Parameter, null);
            case ConvertCall { Collation: null } convert:
                return Conversion(convert.DataType, convert.Parameter, convert.Style);
            case LeftFunctionCall { Collation: null } left:
                return Builtin("LEFT", [.. left.Parameters]);
            case RightFunctionCall { Collation: null } right:
                return Builtin("RIGHT", [.. right.Parameters]);
            case FunctionCall { CallTarget: null, OverClause: null, Collation: null } call:
                var name = call.FunctionName.Value.ToUpperInvariant();
                if (AggregateKinds.Of(name) is { } kind)
                {
                    return Aggregate(call, kind);
                }

                if (call.UniqueRowFilter != UniqueRowFilter.NotSpecified || call.WithinGroupClause is not null)
                {
                    throw new NotSupportedException($"modifiers of function {name}");
                }

                return name == "CHOOSE" && call.Parameters.Count >= 2 ? Choose(call.Parameters) : Builtin(name, [.. call.Parameters]);
            default:
                throw new NotSupportedException(expression.GetType().Name);
        }
    }

    private BoundExpression Choose(IList<ScalarExpression> arguments) =>
        Case(
            DominantOperator.Choose,
            [.. Enumerable.Range(1, arguments.Count - 1).Select(position =>
                Compare(OperatorTypeCallbacks.EqualKind, Scalar(arguments[0]), BuiltinArguments.IntConstant(arena, position)))],
            [.. arguments.Skip(1).Select(Scalar), UntypedNull()]);

    private TypeInfo Padded(TypeInfo type) => session.Settings.AnsiPaddingOn ? TrimFlagRules.SetNoTrimOn(type) : type;

    private BoundExpression Variable(VariableReference variable)
    {
        if (variables is null || !variables.TryGetValue(variable.Name, out var declared))
        {
            throw new NotSupportedException($"variable {variable.Name} without a known declaration");
        }

        var collation = declared.Collation?.Name ?? session.Collations.DatabaseCollationName;
        if (declared.IsStringFamily && !CollationWords.TryGet(collation, out _))
        {
            throw new NotSupportedException($"collation word of {collation}");
        }

        var type = Padded(SqlTypeInfo.ToOperandType(declared, collation, true) ?? throw new NotSupportedException($"operand of category {declared.Category}"));
        var value = new VariableValueReference(variable.Name, type.CollationWord) { DeclaredType = type };
        return new BoundExpression(new IdentifierOperator(arena, type, Line(variable), value) { Coercibility = CoercibleLabel });
    }

    private BoundExpression Unary(UnaryExpression unary)
    {
        var operand = Scalar(unary.Expression);
        if (unary.UnaryExpressionType == UnaryExpressionType.Positive)
        {
            throw new NotSupportedException("unary plus");
        }

        if (unary.UnaryExpressionType == UnaryExpressionType.BitwiseNot)
        {
            return ArithmeticGeneration.Build(arena, BitwiseNotOperation, 0, operand, null, 0, session);
        }

        if (operand.Operator is BoundConstant { Type.Xvt: TdsTypeCode.SqlDecimal or TdsTypeCode.Numeric or TdsTypeCode.SqlInt or TdsTypeCode.SqlFloat or TdsTypeCode.Money } constant)
        {
            constant.Negate();
            return operand;
        }

        return ArithmeticGeneration.Build(arena, NegateOperation, 0, operand, null, 0, session);
    }

    private BoundExpression Arithmetic(BinaryExpression binary)
    {
        var operation = binary.BinaryExpressionType switch
        {
            BinaryExpressionType.Add => 0,
            BinaryExpressionType.Subtract => 1,
            BinaryExpressionType.Multiply => 2,
            BinaryExpressionType.Divide => 3,
            BinaryExpressionType.Modulo => 4,
            BinaryExpressionType.BitwiseAnd => 7,
            BinaryExpressionType.BitwiseOr => 8,
            BinaryExpressionType.BitwiseXor => 9,
            _ => throw new NotSupportedException($"operator {binary.BinaryExpressionType}"),
        };
        return new BoundExpression(
            new ArithmeticOperator(arena, operation, BoundOperator.EmptyType, Line(binary)),
            Scalar(binary.FirstExpression),
            Scalar(binary.SecondExpression));
    }

    private BoundExpression Conversion(DataTypeReference target, ScalarExpression operand, ScalarExpression? style)
    {
        if (target is XmlDataTypeReference { XmlSchemaCollection: not null })
        {
            throw new NotSupportedException("conversion to typed xml");
        }

        var error = DeclaredTypeCheck.Check(target, session.Catalog.Scanned?.TypeAliases ?? new Dictionary<string, SqlType>(StringComparer.OrdinalIgnoreCase));
        if (error != 0)
        {
            session.Report(new EngineError(error, null, error == DeclaredTypeCheck.NotASystemType ? 2 : 1));
            return UntypedNull();
        }

        var declared = SqlTypeReferenceResolver.Resolve(target, columnCollation: null, session.Catalog.Scanned?.TypeAliases, unsizedStringOrBinaryDefaultLength: 30)
            ?? throw new NotSupportedException("conversion target type");
        if (declared.Category == SqlTypeCategory.Vector)
        {
            throw new NotSupportedException("conversion to vector");
        }

        var collation = declared.Collation?.Name ?? session.Collations.DatabaseCollationName;
        var type = SqlTypeInfo.ToOperandType(declared, collation, true) ?? throw new NotSupportedException($"conversion target of category {declared.Category}");
        var number = style switch
        {
            null => 0,
            IntegerLiteral literal => int.Parse(literal.Value, CultureInfo.InvariantCulture),
            _ => throw new NotSupportedException("conversion style expression"),
        };
        return new BoundExpression(new BoundConvert(arena, type, 0, number, Line(operand)), Scalar(operand));
    }

    private BoundExpression Builtin(string name, IList<ScalarExpression> arguments)
    {
        if (name == CurrentTimestampName)
        {
            name = "GETDATE";
        }

        var entry = BuiltinRuleTable.Find(name, arguments.Count) ?? throw new NotSupportedException($"function {name}");
        if (DatePartKeywords.DatePartOfShorthand(entry.Id) is { } part)
        {
            var datePart = BuiltinRuleTable.Find("datepart", 2) ?? throw new NotSupportedException("function DATEPART");
            return new BoundExpression(new BoundIntrinsic(arena, datePart), BuiltinArguments.IntConstant(arena, part), Scalar(arguments[0]));
        }

        BoundExpression[] written = [.. arguments.Select((argument, index) => index == 0 && DatePartKeywords.TakesKeyword(entry.Id) ? Keyword(argument) : Scalar(argument))];
        return new BoundExpression(new BoundIntrinsic(arena, entry), BuiltinArguments.Complete(arena, entry, written, session.Settings.OmittedLogBaseAndRoundFunctionGetValues));
    }

    private BoundExpression Keyword(ScalarExpression argument) =>
        argument.FirstTokenIndex == argument.LastTokenIndex
        && DatePartKeywords.ValueOf(argument.ScriptTokenStream[argument.FirstTokenIndex].Text) is { } value
            ? BuiltinArguments.IntConstant(arena, value)
            : throw new NotSupportedException("error 155: the argument is not a date part name");

    private BoundExpression Case(DominantOperator current, BoundExpression[] conditions, BoundExpression[] results) =>
        new(new BoundCase(arena, current, conditions.Length), [.. conditions, .. results]);

    private BoundExpression Otherwise(ScalarExpression? expression) => expression is null ? UntypedNull() : Scalar(expression);

    private BoundExpression UntypedNull() =>
        new(new BoundConstant(arena, TypeInfoConstruction.Init(UntypedCode), new RuleConstant(false, true, 0, NullTag), CoercibleLabel));

    private BoundExpression Compare(int kind, BoundExpression left, BoundExpression right) =>
        new(new BoundComparison(arena, kind), left, right);

    private BoundExpression Equal(ScalarExpression left, ScalarExpression right) =>
        Compare(OperatorTypeCallbacks.EqualKind, Scalar(left), Scalar(right));

    private BoundExpression Negated(BoundExpression test, bool negated) =>
        negated ? new BoundExpression(new BoundLogical(arena, BoundLogical.NotKind), test) : test;

    private BoundExpression NullTest(BoundExpression operand, bool negated) =>
        Compare(negated ? OperatorTypeCallbacks.IsNotKind : OperatorTypeCallbacks.IsKind, operand, UntypedNull());

    private BoundExpression Between(BooleanTernaryExpression between)
    {
        var low = Compare(BoundComparison.GreaterOrEqualKind, Scalar(between.FirstExpression), Scalar(between.SecondExpression));
        var high = Compare(BoundComparison.LessOrEqualKind, Scalar(between.FirstExpression), Scalar(between.ThirdExpression));
        return Negated(
            new BoundExpression(new BoundLogical(arena, BoundLogical.AndKind), low, high),
            between.TernaryExpressionType == BooleanTernaryExpressionType.NotBetween);
    }

    private BoundExpression InList(InPredicate list)
    {
        BoundExpression[] tests = [.. list.Values.Select(value => Equal(list.Expression, value))];
        var any = tests.Length == 1 ? tests[0] : new BoundExpression(new BoundLogical(arena, BoundLogical.OrKind), tests);
        return Negated(any, list.NotDefined);
    }

    private BoundExpression Like(LikePredicate like)
    {
        var entry = BuiltinRuleTable.Find("like", 2) ?? throw new NotSupportedException("function LIKE");
        var escape = like.EscapeExpression is null ? UntypedNull() : Scalar(like.EscapeExpression);
        return Negated(
            new BoundExpression(new BoundIntrinsic(arena, entry), Scalar(like.FirstExpression), Scalar(like.SecondExpression), escape),
            like.NotDefined);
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
        return new BoundExpression(new BoundConstant(arena, Padded(operand), constant, CoercibleLabel));
    }
}
