using System.Globalization;
using SilentScan.Core.Optimizer.Cardinality;
using SilentScan.Core.Optimizer.Ir;
using SilentScan.Core.TypeInference;

namespace SilentScan.Core.Optimizer.Algebrizer;

public sealed partial class BoundExpressionBuilder(ColRefTable colRefs, BindSession session, ScalarDerivation derivation)
{
    private const byte NullTag = 0xff;

    private const byte CoercibleLabel = 1;

    private const byte ImplicitLabel = 2;

    private const byte ExplicitLabel = 4;

    private const byte UntypedCode = 0x1f;

    private const byte NotNullFlag = 1;

    private const int NegateOperation = 5;

    private const int BitwiseNotOperation = 10;

    private const int DoublePipeOperation = 0xe;

    private const int DatePartId = 0xe1;

    private const string CurrentTimestampName = "CURRENTTIMESTAMP";

    private const int InvalidDatePartName = 155;

    public BoundExpression Build(ScalarOp op)
    {
        ArgumentNullException.ThrowIfNull(op);
        return op switch
        {
            ScaColRef column => BuildColumn(column.ColRef),
            ScaConst constant => BuildConstant(constant),
            ScaParam parameter => BuildParameter(parameter),
            ScaConvert convert => BuildConvert(convert),
            ScaComp comparison => BuildComparison(comparison),
            ScaIsNull isNull => BuildNullTest(isNull),
            ScaLogical logical => Node(new BoundLogical(derivation.Arena, LogicalKind(logical.Operator)), [.. logical.Children]),
            ScaArithmetic { IsUnary: true } unary => BuildNegation(unary.Right),
            ScaUnsupported { ComplementOperand: { } operand } => BuildComplement(operand),
            ScaArithmetic arithmetic when !session.Settings.DoublePipeConcatenation && arithmetic.Operator == "Concat" => throw new NotSupportedException("|| needs the string concatenation operator switch"),
            ScaArithmetic arithmetic => Node(new ArithmeticOperator(derivation.Arena, OperationOf(arithmetic.Operator), BoundOperator.EmptyType, 0), arithmetic.Left, arithmetic.Right),
            ScaIntrinsic function => BuildIntrinsic(function),
            ScaCase choice => BuildCase(choice),
            ScaAggFunc aggregate => BuildAggregate(aggregate),
            ScaCollate collate => Node(new BoundCollate(derivation.Arena, collate.CollationName), collate.Child),
            ScaInList list => BuildInList(list),
            ScaLike like => BuildLike(like),
            ScaBetween between => BuildBetween(between),
            ScaSubquery subquery => BuildSubquery(subquery),
            ScaUnsupported unsupported => throw new NotSupportedException($"{nameof(ScaUnsupported)}: {unsupported.Reason}"),
            _ => throw new NotSupportedException(op.GetType().Name),
        };
    }

    private BoundExpression Node(BoundOperator op, params ScalarOp[] children) => new(op, [.. children.Select(Build)]);

    private BoundExpression Underived(int classNo, string missing, ScalarOp[] children) =>
        Node(new BoundUnderivedOperator(derivation.Arena, classNo, missing), children);

    private BoundExpression BuildComplement(ScalarOp operand) =>
        ArithmeticGeneration.Build(derivation.Arena, BitwiseNotOperation, 0, Build(operand), null, 0, session);

    private BoundExpression BuildNegation(ScalarOp operand)
    {
        var built = Build(operand);
        if (built.Operator is BoundConstant { Type.Xvt: TdsTypeCode.SqlDecimal or TdsTypeCode.Numeric or TdsTypeCode.SqlInt or TdsTypeCode.SqlFloat or TdsTypeCode.Money } constant)
        {
            constant.Negate();
            return built;
        }

        return ArithmeticGeneration.Build(derivation.Arena, NegateOperation, 0, built, null, 0, session);
    }

    private BoundExpression BuildNullTest(ScaIsNull test)
    {
        var kind = test.IsNotNull ? OperatorTypeCallbacks.NullTestNegatedKind : OperatorTypeCallbacks.NullTestKind;
        return new BoundExpression(new BoundComparison(derivation.Arena, kind), Build(test.Child), UntypedNull());
    }

    private BoundExpression UntypedNull() =>
        new(new BoundConstant(derivation.Arena, TypeInfoConstruction.Init(UntypedCode), new RuleConstant(false, true, 0, NullTag), CoercibleLabel));

    private static int LogicalKind(LogicalBoolOp op) => op switch
    {
        LogicalBoolOp.And => BoundLogical.AndKind,
        LogicalBoolOp.Or => BoundLogical.OrKind,
        _ => BoundLogical.NotKind,
    };

    private static int OperationOf(string name) => name switch
    {
        "Add" => 0,
        "Subtract" => 1,
        "Multiply" => 2,
        "Divide" => 3,
        "Modulo" => 4,
        "BitwiseAnd" => 7,
        "BitwiseOr" => 8,
        "BitwiseXor" => 9,
        "Concat" => DoublePipeOperation,
        _ => throw new NotSupportedException($"{nameof(ScaArithmetic)} operator {name}"),
    };

    private string CollationNameOf(SqlType type)
    {
        var name = type.Collation?.Name ?? session.Collations.DatabaseCollationName;
        return !type.IsStringFamily || CollationWords.TryGet(name, out _)
            ? name
            : throw new NotSupportedException($"collation word of {name}");
    }

    private TypeInfo TypeOf(SqlType? type, bool nullable, string subject)
    {
        if (type is null)
        {
            throw new NotSupportedException($"type of {subject}");
        }

        var operand = SqlTypeInfo.ToOperandType(type, CollationNameOf(type), nullable)
            ?? throw new NotSupportedException($"not read: typing of a {type.Category} operand");
        if (operand.Xvt == TdsTypeCode.UserDefined && !_admitsSystemClr)
        {
            throw new NotSupportedException($"not read: typing of a {type.Category} operand");
        }

        return session.Settings.AnsiPaddingOn ? TrimFlagRules.SetNoTrimOn(operand) : operand;
    }

    private BoundExpression Identifier(TypeInfo type, byte coercibility, ValueReference value) =>
        new(new IdentifierOperator(derivation.Arena, type, 0, value) { Coercibility = coercibility });

    private BoundExpression Computed(TypeInfo type, byte coercibility) =>
        Identifier(type, coercibility, new ComputedValueReference(string.Empty, type.CollationWord, false));

    private static byte LabelOf(SqlType? type, byte fallback) =>
        type?.Collation?.Source == CollationSource.ExplicitCollateClause ? ExplicitLabel : fallback;

    private BoundExpression BuildColumn(ColRefId id)
    {
        var column = colRefs.Get(id);
        if (column.WindowCall is { } call)
        {
            return BuildAggregate(call);
        }

        var type = TypeOf(column.Type, column.IsNullable, "a column");
        var reference = new ScannedColumnValueReference(column.BaseColumnName ?? column.DebugName, type.CollationWord) { TableName = column.BaseTable?.QualifiedName };
        return Identifier(type, LabelOf(column.Type, ImplicitLabel), reference);
    }

    private BoundExpression BuildConstant(ScaConst constant)
    {
        if (constant.IsNull)
        {
            var untyped = constant.Type is null
                ? TypeInfoConstruction.Init(UntypedCode)
                : TypeOf(constant.Type, true, "a constant");
            return new BoundExpression(new BoundConstant(derivation.Arena, untyped, new RuleConstant(false, true, 0, NullTag), CoercibleLabel));
        }

        var type = TypeOf(constant.Type, false, constant.Type is null ? $"the keyword argument {constant.Value}" : "a constant");
        if (constant.Value is decimal)
        {
            type = type with { Xvt = TdsTypeCode.Numeric };
        }

        var text = Convert.ToString(constant.Value, CultureInfo.InvariantCulture);
        var number = constant.Value is long whole and >= int.MinValue and <= int.MaxValue ? (int)whole : constant.Value as int? ?? 0;
        var bytes = constant.Value is string held ? held.Length * (constant.Type!.IsUnicodeString ? 2 : 1) : 0;
        var value = new RuleConstant(false, false, number, constant.VariantTag, text, bytes);
        return new BoundExpression(new BoundConstant(derivation.Arena, type, value, LabelOf(constant.Type, CoercibleLabel)));
    }

    private BoundExpression BuildParameter(ScaParam parameter)
    {
        var declared = parameter.Type ?? (colRefs.VariableTypes.TryGetValue(parameter.Name, out var found) ? found : null);
        var type = TypeOf(declared, true, "an undeclared variable");
        return Identifier(type, CoercibleLabel, new VariableValueReference(parameter.Name, type.CollationWord) { DeclaredType = type });
    }

    private BoundExpression BuildConvert(ScaConvert convert)
    {
        if (convert.DeclarationError != 0)
        {
            session.Report(new EngineError(convert.DeclarationError, null, 1));
            return UntypedNull();
        }

        var declared = convert.TargetType;
        var target = SqlTypeInfo.ToOperandType(declared, CollationNameOf(declared), true) is { Xvt: not TdsTypeCode.UserDefined } found
            ? found
            : throw new NotSupportedException($"conversion target of category {declared.Category}");
        return Node(new BoundConvert(derivation.Arena, target, 0, 0, 0), convert.Child);
    }

    private BoundExpression BuildComparison(ScaComp comparison)
    {
        if (comparison.IsNullSafe)
        {
            throw new NotSupportedException($"{nameof(ScaComp)} IS DISTINCT FROM");
        }

        var kind = comparison.Operator switch
        {
            ComparisonOperator.Equal => OperatorTypeCallbacks.EqualKind,
            ComparisonOperator.NotEqual => OperatorTypeCallbacks.NotEqualKind,
            ComparisonOperator.LessThan => BoundComparison.LessKind,
            ComparisonOperator.LessThanOrEqual => BoundComparison.LessOrEqualKind,
            ComparisonOperator.GreaterThan => BoundComparison.GreaterKind,
            ComparisonOperator.GreaterThanOrEqual => BoundComparison.GreaterOrEqualKind,
            _ => throw new NotSupportedException($"{nameof(ScaComp)} operator {comparison.Operator}"),
        };
        return Node(new BoundComparison(derivation.Arena, kind), comparison.Left, comparison.Right);
    }

    private BoundExpression BuildIntrinsic(ScaIntrinsic function)
    {
        var name = function.FunctionName.ToUpperInvariant();
        ScalarOp[] arguments = [.. function.Arguments];
        if (name == "COALESCE")
        {
            return BuildCoalesce(arguments);
        }

        if (name == "NULLIF" && arguments.Length == 2)
        {
            return BuildNullIf(arguments[0], arguments[1]);
        }

        if (name == "IIF" && arguments.Length == 3)
        {
            return Case(DominantOperator.Case, [Build(arguments[0])], [Build(arguments[1]), Build(arguments[2])]);
        }

        if (name == "CHOOSE" && arguments.Length >= 2)
        {
            return BuildChoose(arguments);
        }

        var declared = function.ExplicitReturnType;
        if (declared is null && session.Catalog.Scanned is { } catalog && catalog.TryGetScalarFunctionReturnType(function.FunctionName, out var returned))
        {
            declared = returned;
        }

        if (declared is not null)
        {
            var type = TypeOf(declared, true, function.FunctionName);
            return Computed(type, ImplicitLabel);
        }

        if (name == CurrentTimestampName)
        {
            name = "GETDATE";
        }

        return BuiltinRuleTable.Find(name, arguments.Length) is { } entry
            ? BuildBuiltin(entry, arguments)
            : throw new NotSupportedException($"{nameof(ScaIntrinsic)} {name}");
    }

    private BoundExpression Case(DominantOperator current, BoundExpression[] conditions, BoundExpression[] results) =>
        new(new BoundCase(derivation.Arena, current, conditions.Length), [.. conditions, .. results]);

    private BoundExpression BuildBuiltin(BuiltinRuleEntry entry, ScalarOp[] arguments)
    {
        if (DatePartKeywords.DatePartOfShorthand(entry.Id) is { } part)
        {
            var datePart = BuiltinRuleTable.Find("datepart", 2) ?? throw new NotSupportedException($"builtin {DatePartId}");
            return new BoundExpression(new BoundIntrinsic(derivation.Arena, datePart), BuiltinArguments.IntConstant(derivation.Arena, part), Build(arguments[0]));
        }

        BoundExpression[] written = [.. arguments.Select((argument, index) => index == 0 && DatePartKeywords.TakesKeyword(entry.Id) ? BuildKeyword(argument) : Build(argument))];
        var completed = BuiltinArguments.Complete(derivation.Arena, entry, written, session.Settings.OmittedLogBaseAndRoundFunctionGetValues);
        return new BoundExpression(new BoundIntrinsic(derivation.Arena, entry), completed);
    }

    private BoundExpression BuildKeyword(ScalarOp argument) =>
        argument is ScaConst { Type: null, Value: string keyword } && DatePartKeywords.ValueOf(keyword) is { } value
            ? BuiltinArguments.IntConstant(derivation.Arena, value)
            : throw new NotSupportedException($"error {InvalidDatePartName}: the argument is not a date part name");

    private BoundExpression BuildCase(ScaCase choice)
    {
        BoundExpression[] conditions = [.. choice.Branches.Select(branch => Build(branch.When))];
        BoundExpression[] results = [.. choice.Branches.Select(branch => Build(branch.Then)), choice.Else is null ? UntypedNull() : Build(choice.Else)];
        return Case(DominantOperator.Case, conditions, results);
    }

    private BoundExpression BuildCoalesce(ScalarOp[] arguments)
    {
        BoundExpression[] conditions = [.. arguments.Take(arguments.Length - 1).Select(argument => BuildNullTest(new ScaIsNull(argument, true)))];
        BoundExpression[] results = [.. arguments.Select(Build)];
        return Case(DominantOperator.Coalesce, conditions, results);
    }

    private BoundExpression BuildChoose(ScalarOp[] arguments)
    {
        BoundExpression[] conditions = [.. Enumerable.Range(1, arguments.Length - 1).Select(position =>
            BuildComparison(new ScaComp(ComparisonOperator.Equal, arguments[0], new ScaConst((long)position, new SqlType(SqlTypeCategory.Int), false))))];
        BoundExpression[] results = [.. arguments.Skip(1).Select(Build), UntypedNull()];
        return Case(DominantOperator.Choose, conditions, results);
    }

    private BoundExpression BuildNullIf(ScalarOp first, ScalarOp second)
    {
        var condition = BuildComparison(new ScaComp(ComparisonOperator.Equal, first, second));
        return Case(DominantOperator.NullIf, [condition], [UntypedNull(), Build(first)]);
    }

    private BoundExpression BuildInList(ScaInList list)
    {
        BoundExpression[] tests = [.. list.Values.Select(value => BuildComparison(new ScaComp(ComparisonOperator.Equal, list.Column, value)))];
        var any = tests.Length == 1 ? tests[0] : new BoundExpression(new BoundLogical(derivation.Arena, BoundLogical.OrKind), tests);
        return Negated(any, list.IsNot);
    }

    private BoundExpression BuildBetween(ScaBetween between)
    {
        var low = BuildComparison(new ScaComp(ComparisonOperator.GreaterThanOrEqual, between.Column, between.Low));
        var high = BuildComparison(new ScaComp(ComparisonOperator.LessThanOrEqual, between.Column, between.High));
        return Negated(new BoundExpression(new BoundLogical(derivation.Arena, BoundLogical.AndKind), low, high), between.IsNot);
    }

    private BoundExpression BuildLike(ScaLike like)
    {
        var escape = like.Escape is null ? UntypedNull() : Build(like.Escape);
        var entry = BuiltinRuleTable.Find("like", 2) ?? throw new NotSupportedException($"{nameof(ScaLike)}");
        return Negated(new BoundExpression(new BoundIntrinsic(derivation.Arena, entry), Build(like.Column), Build(like.Pattern), escape), like.IsNot);
    }

    private BoundExpression Negated(BoundExpression test, bool negated) =>
        negated ? new BoundExpression(new BoundLogical(derivation.Arena, BoundLogical.NotKind), test) : test;

    private BoundExpression BuildSubquery(ScaSubquery subquery)
    {
        if (subquery.Kind is SubqueryKind.Exists or SubqueryKind.NotExists)
        {
            var exists = TypeInfoConstruction.Init(TdsTypeCode.Bit) with { Flags = NotNullFlag };
            return Computed(exists, CoercibleLabel);
        }

        var output = OutputOf(subquery.Subquery);
        if (subquery.Kind == SubqueryKind.Scalar)
        {
            var column = colRefs.Get(output);
            var type = TypeOf(column.Type, true, "a subquery column");
            return Computed(type, LabelOf(column.Type, ImplicitLabel));
        }

        var test = BuildComparison(new ScaComp(ComparisonOperator.Equal, subquery.LeftExpr!, new ScaColRef(output)));
        return Negated(test, subquery.Kind == SubqueryKind.NotIn);
    }

    private static ColRefId OutputOf(RelOp op) => op switch
    {
        RelGet { OutputCols.Count: 1 } get => get.OutputCols[0],
        RelProject { OutputCols.Count: 1 } project => project.OutputCols[0],
        RelGroupBy { OutputCols.Count: 1 } group => group.OutputCols[0],
        RelSelect select => OutputOf(select.Child),
        RelSort sort => OutputOf(sort.Child),
        RelTop top => OutputOf(top.Child),
        _ => throw new NotSupportedException($"{nameof(ScaSubquery)} output column"),
    };
}
