using Microsoft.SqlServer.TransactSql.ScriptDom;
using SilentScan.Core.Parsing;
using SilentScan.Core.Rules;

namespace SilentScan.Core.TypeInference;

public static class ExpressionTypeInferencer
{
    public static SqlType? Resolve(
        ScalarExpression expression, Func<ScalarExpression, SqlType?> resolveLeaf, IReadOnlyDictionary<string, SqlType>? typeAliases)
    {
        var baseType = ResolveCore(expression, resolveLeaf, typeAliases);
        return expression is PrimaryExpression { Collation.Value: { } collationName } && baseType is { IsStringFamily: true }
            ? baseType with { Collation = new Collation(collationName, CollationSource.ExplicitCollateClause) }
            : baseType;
    }

    private static SqlType? ResolveCore(
        ScalarExpression expression, Func<ScalarExpression, SqlType?> resolveLeaf, IReadOnlyDictionary<string, SqlType>? typeAliases) => expression switch
    {
        Literal literal => LiteralTypeResolver.Resolve(literal),

        ParenthesisExpression parenthesis => Resolve(parenthesis.Expression, resolveLeaf, typeAliases),

        UnaryExpression unary => ResolveUnary(unary, resolveLeaf, typeAliases),

        AtTimeZoneCall atTimeZone => ResolveAtTimeZone(Resolve(atTimeZone.DateValue, resolveLeaf, typeAliases)),

        OdbcFunctionCall odbc => OdbcFunctionTypes.Resolve(
            odbc, p => Resolve(p, resolveLeaf, typeAliases), (name, parameters) => ResolveBuiltinCall(name, parameters, resolveLeaf, typeAliases)),

        PartitionFunctionCall => new SqlType(SqlTypeCategory.Int),

        IdentityFunctionCall identity => SqlTypeReferenceResolver.Resolve(identity.DataType, columnCollation: null, typeAliases),

        CastCall castCall => ResolveCast(castCall.DataType, castCall.Parameter, resolveLeaf, typeAliases),

        ConvertCall convertCall => ResolveCast(convertCall.DataType, convertCall.Parameter, resolveLeaf, typeAliases),

        TryCastCall tryCastCall => ResolveCast(tryCastCall.DataType, tryCastCall.Parameter, resolveLeaf, typeAliases),

        TryConvertCall tryConvertCall => ResolveCast(tryConvertCall.DataType, tryConvertCall.Parameter, resolveLeaf, typeAliases),

        BinaryExpression binary => ResolveBinary(binary, resolveLeaf, typeAliases),

        NullIfExpression nullIf => Resolve(nullIf.FirstExpression, resolveLeaf, typeAliases),

        CoalesceExpression coalesce => CombineBranches(coalesce.Expressions, resolveLeaf, typeAliases),

        IIfCall iif => CombineBranches([iif.ThenExpression, iif.ElseExpression], resolveLeaf, typeAliases),

        SearchedCaseExpression searched => CombineCase(searched.WhenClauses, searched.ElseExpression, resolveLeaf, typeAliases),

        SimpleCaseExpression simple => CombineCase(simple.WhenClauses, simple.ElseExpression, resolveLeaf, typeAliases),

        FunctionCall { WithinGroupClause.OrderByClause.OrderByElements: [var ordered, ..] } distribution
            when DerivedResultFunctionTypes.IsOrderedSetDistribution(distribution.FunctionName.Value) => Resolve(ordered.Expression, resolveLeaf, typeAliases),

        FunctionCall { FunctionName.Value: var groupingName } when string.Equals(groupingName, "GROUPING", StringComparison.OrdinalIgnoreCase) =>
            new SqlType(SqlTypeCategory.TinyInt),

        FunctionCall { FunctionName.Value: var groupingIdName } when string.Equals(groupingIdName, "GROUPING_ID", StringComparison.OrdinalIgnoreCase) =>
            new SqlType(SqlTypeCategory.Int),

        FunctionCall { CallTarget: MultiPartIdentifierCallTarget mpTarget } mpMethodCall =>
            MethodCallTypeResolver.Resolve(
                resolveLeaf(new ColumnReferenceExpression { MultiPartIdentifier = mpTarget.MultiPartIdentifier }),
                mpMethodCall.FunctionName.Value,
                mpMethodCall.Parameters,
                typeAliases)
            ?? resolveLeaf(mpMethodCall),

        FunctionCall { CallTarget: ExpressionCallTarget exprTarget } methodCall => MethodCallTypeResolver.Resolve(
            Resolve(exprTarget.Expression, resolveLeaf, typeAliases),
            methodCall.FunctionName.Value,
            methodCall.Parameters,
            typeAliases),

        FunctionCall { ReturnType: [var returnTypeRef] } jsonReturning
            when IsJsonReturningFunction(jsonReturning.FunctionName.Value) =>
            SqlTypeReferenceResolver.Resolve(returnTypeRef, columnCollation: null, typeAliases, unsizedStringOrBinaryDefaultLength: 30),

        FunctionCall functionCall when IsJsonConstructingWithJsonInput(functionCall, resolveLeaf, typeAliases) =>
            new SqlType(SqlTypeCategory.Json, IsMax: true),

        FunctionCall functionCall => ResolveBuiltinCall(functionCall.FunctionName.Value, functionCall.Parameters, resolveLeaf, typeAliases),

        LeftFunctionCall left => ResolveBuiltinCall("LEFT", left.Parameters, resolveLeaf, typeAliases),

        RightFunctionCall right => ResolveBuiltinCall("RIGHT", right.Parameters, resolveLeaf, typeAliases),

        ParameterlessCall parameterless => BuiltinFunctionTypeResolver.ResolveParameterlessCall(parameterless.ParameterlessCallType),

        ParseCall parse => SqlTypeReferenceResolver.Resolve(parse.DataType, columnCollation: null, typeAliases, unsizedStringOrBinaryDefaultLength: 30),

        TryParseCall tryParse => SqlTypeReferenceResolver.Resolve(tryParse.DataType, columnCollation: null, typeAliases, unsizedStringOrBinaryDefaultLength: 30),

        GlobalVariableExpression global => BuiltinFunctionTypeResolver.ResolveGlobalVariable(global.Name) ?? resolveLeaf(expression),

        _ => resolveLeaf(expression),
    };

    internal static bool IsJsonReturningFunction(string name) =>
        string.Equals(name, "JSON_VALUE", StringComparison.OrdinalIgnoreCase)
        || string.Equals(name, "JSON_OBJECT", StringComparison.OrdinalIgnoreCase)
        || string.Equals(name, "JSON_ARRAY", StringComparison.OrdinalIgnoreCase)
        || string.Equals(name, "JSON_OBJECTAGG", StringComparison.OrdinalIgnoreCase)
        || string.Equals(name, "JSON_ARRAYAGG", StringComparison.OrdinalIgnoreCase);

    private static bool IsJsonConstructingWithJsonInput(
        FunctionCall functionCall, Func<ScalarExpression, SqlType?> resolveLeaf, IReadOnlyDictionary<string, SqlType>? typeAliases)
    {
        var name = functionCall.FunctionName.Value;
        if (!string.Equals(name, "JSON_OBJECT", StringComparison.OrdinalIgnoreCase)
            && !string.Equals(name, "JSON_ARRAY", StringComparison.OrdinalIgnoreCase)
            && !string.Equals(name, "JSON_OBJECTAGG", StringComparison.OrdinalIgnoreCase)
            && !string.Equals(name, "JSON_ARRAYAGG", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        return functionCall.JsonParameters.Any(p => Resolve(p.JsonValue, resolveLeaf, typeAliases)?.Category == SqlTypeCategory.Json)
            || functionCall.Parameters.Any(p => Resolve(p is JsonKeyValue kv ? kv.JsonValue : p, resolveLeaf, typeAliases)?.Category == SqlTypeCategory.Json);
    }

    private static SqlType? ResolveCast(
        DataTypeReference dataType, ScalarExpression operandExpression, Func<ScalarExpression, SqlType?> resolveLeaf, IReadOnlyDictionary<string, SqlType>? typeAliases)
    {
        var target = SqlTypeReferenceResolver.Resolve(dataType, columnCollation: null, typeAliases, unsizedStringOrBinaryDefaultLength: 30);
        if (target is { IsStringFamily: true, Collation: null }
            && Resolve(operandExpression, resolveLeaf, typeAliases) is { IsStringFamily: true, Collation: { } operandCollation })
        {
            return target with { Collation = operandCollation };
        }

        return target;
    }

    private static bool IsNegatedSmallestInt(UnaryExpression unary)
    {
        if (unary.UnaryExpressionType != UnaryExpressionType.Negative)
        {
            return false;
        }

        var inner = unary.Expression;
        while (inner is ParenthesisExpression paren)
        {
            inner = paren.Expression;
        }

        return inner is IntegerLiteral { Value: "2147483648" } or NumericLiteral { Value: "2147483648" };
    }

    private static SqlType? ResolveUnary(UnaryExpression unary, Func<ScalarExpression, SqlType?> resolveLeaf, IReadOnlyDictionary<string, SqlType>? typeAliases)
    {
        if (IsNegatedSmallestInt(unary))
        {
            return new SqlType(SqlTypeCategory.Int);
        }

        var operand = Resolve(unary.Expression, resolveLeaf, typeAliases);
        if (operand is null)
        {
            return null;
        }

        if (unary.UnaryExpressionType == UnaryExpressionType.BitwiseNot)
        {
            return operand.Category is SqlTypeCategory.Bit or SqlTypeCategory.TinyInt
                or SqlTypeCategory.SmallInt or SqlTypeCategory.Int or SqlTypeCategory.BigInt
                ? operand
                : null;
        }

        if (unary.UnaryExpressionType is UnaryExpressionType.Negative or UnaryExpressionType.Positive
            && !operand.IsNumericFamily && operand.Category != SqlTypeCategory.Bit)
        {
            return null;
        }

        return unary.UnaryExpressionType == UnaryExpressionType.Negative && operand is { Category: SqlTypeCategory.TinyInt }
            ? new SqlType(SqlTypeCategory.SmallInt)
            : operand;
    }

    private const int DateTimeFractionalScale = 3;

    private static SqlType? ResolveAtTimeZone(SqlType? input) => input?.Category switch
    {
        SqlTypeCategory.DateTime => new SqlType(SqlTypeCategory.DateTimeOffset, Scale: DateTimeFractionalScale),
        SqlTypeCategory.SmallDateTime => new SqlType(SqlTypeCategory.DateTimeOffset, Scale: 0),
        SqlTypeCategory.DateTime2 or SqlTypeCategory.DateTimeOffset when input.Scale is { } scale => new SqlType(SqlTypeCategory.DateTimeOffset, Scale: scale),
        _ => null,
    };

    private static bool TryResolveDerivedShape(
        string name, IList<ScalarExpression> parameters, Func<ScalarExpression, SqlType?> resolveLeaf, IReadOnlyDictionary<string, SqlType>? typeAliases, out SqlType? result)
    {
        if (string.Equals(name, "STRING_AGG", StringComparison.OrdinalIgnoreCase) && parameters.Count == 2)
        {
            result = BuiltinFunctionTypeResolver.ResolveStringAggResult(
                Resolve(parameters[0], resolveLeaf, typeAliases),
                Resolve(parameters[1], resolveLeaf, typeAliases));
            return true;
        }

        if (DerivedResultFunctionTypes.IsValueOfFirstArgument(name))
        {
            result = parameters.Count > 0 ? Resolve(parameters[0], resolveLeaf, typeAliases) : null;
            return true;
        }

        if (DerivedResultFunctionTypes.IsBoundedComparison(name))
        {
            result = parameters.Count > 0 ? DerivedResultFunctionTypes.BoundComparisonResult(CombineBranches(parameters, resolveLeaf, typeAliases)) : null;
            return true;
        }

        if (DerivedResultFunctionTypes.IsChoice(name))
        {
            result = parameters.Count > 1 ? CombineBranches([.. parameters.Skip(1)], resolveLeaf, typeAliases) : null;
            return true;
        }

        if (DerivedResultFunctionTypes.IsDerived(name))
        {
            result = DerivedResultFunctionTypes.Resolve(name, parameters, p => Resolve(p, resolveLeaf, typeAliases));
            return true;
        }

        result = null;
        return false;
    }

    private static SqlType? ResolveBuiltinCall(
        string name, IList<ScalarExpression> parameters, Func<ScalarExpression, SqlType?> resolveLeaf, IReadOnlyDictionary<string, SqlType>? typeAliases)
    {
        if (TryResolveDerivedShape(name, parameters, resolveLeaf, typeAliases, out var derived))
        {
            return derived;
        }

        if (string.Equals(name, "ISNULL", StringComparison.OrdinalIgnoreCase) && parameters.Count == 2 && parameters[0] is NullLiteral)
        {
            return parameters[1] is NullLiteral
                ? new SqlType(SqlTypeCategory.Int)
                : Resolve(parameters[1], resolveLeaf, typeAliases);
        }

        if (BuiltinFunctionTypeResolver.TryGetArgumentTypeIndex(name, parameters.Count) is { } argumentIndex && parameters.Count > argumentIndex)
        {
            var argumentType = Resolve(parameters[argumentIndex], resolveLeaf, typeAliases);
            var narrowed = DerivedResultFunctionTypes.NarrowToLiteralLength(
                name, parameters, argumentType, DerivedResultFunctionTypes.AdjustCaseMapping(name, BuiltinFunctionTypeResolver.AdjustArgumentTypeFunctionResult(name, argumentType)));
            var stuffed = DerivedResultFunctionTypes.ResolveStuffLength(
                name, parameters, argumentType, parameters.Count > 3 ? Resolve(parameters[3], resolveLeaf, typeAliases) : null, narrowed);
            return BuiltinFunctionTypeResolver.PromoteForUnicodeOperand(name, parameters, stuffed, p => Resolve(p, resolveLeaf, typeAliases));
        }

        if (BuiltinFunctionTypeResolver.TryGetMaxWidenedArgumentIndex(name) is { } maxWidenedIndex)
        {
            return parameters.Count > maxWidenedIndex
                ? BuiltinFunctionTypeResolver.ResolveMaxWidenedReturnType(Resolve(parameters[maxWidenedIndex], resolveLeaf, typeAliases))
                : null;
        }

        if (ArgumentShapedFunctionTypes.IsArgumentShaped(name) && parameters.Count > 0)
        {
            return ArgumentShapedFunctionTypes.Resolve(name, Resolve(parameters[0], resolveLeaf, typeAliases));
        }

        return BuiltinFunctionTypeResolver.ResolveFixedReturnType(name);
    }

    private static SqlType? ResolveBinary(BinaryExpression binary, Func<ScalarExpression, SqlType?> resolveLeaf, IReadOnlyDictionary<string, SqlType>? typeAliases)
    {
        var left = Resolve(binary.FirstExpression, resolveLeaf, typeAliases);
        var right = Resolve(binary.SecondExpression, resolveLeaf, typeAliases);
        var narrowedLeft = right?.Category == SqlTypeCategory.Decimal ? TryNarrowIntegerLiteralToDecimal(binary.FirstExpression) : null;
        var narrowedRight = left?.Category == SqlTypeCategory.Decimal ? TryNarrowIntegerLiteralToDecimal(binary.SecondExpression) : null;
        return ResolveBinaryTypes(binary.BinaryExpressionType, left, right, narrowedLeft, narrowedRight);
    }

    internal static SqlType? ResolveBinaryTypes(
        BinaryExpressionType op,
        SqlType? left,
        SqlType? right,
        SqlType? narrowedLeft = null,
        SqlType? narrowedRight = null)
    {
        if (op == BinaryExpressionType.Concat)
        {
            if (left is null || right is null)
            {
                return null;
            }

            if (IsBinaryOrRowVersion(left) && IsBinaryOrRowVersion(right))
            {
                return ConcatenateBinary(AsConcatenationOperand(left), AsConcatenationOperand(right));
            }

            var leftText = left.IsStringFamily ? left : DerivedResultFunctionTypes.AsConcatenatedText(left);
            var rightText = right.IsStringFamily ? right : DerivedResultFunctionTypes.AsConcatenatedText(right);
            return leftText is not null && rightText is not null ? CombineStringConcat(leftText, rightText, forceVariableLength: true) : null;
        }

        if (op == BinaryExpressionType.Add && left is { IsStringFamily: true } && right is { IsStringFamily: true })
        {
            return CombineStringConcat(left, right);
        }

        if (op == BinaryExpressionType.Add && left is { IsBinaryFamily: true } && right is { IsBinaryFamily: true })
        {
            return ConcatenateBinary(left, right);
        }

        if (op == BinaryExpressionType.Add && left is not null && right is not null
            && IsBinaryOrRowVersion(left) && IsBinaryOrRowVersion(right))
        {
            return ConcatenateBinary(AsConcatenationOperand(left), AsConcatenationOperand(right));
        }

        if (left is not null && right is not null
            && TryGetBinaryOperatorSymbol(op) is { } opSymbol
            && ToOperatorMatrixKey(left) is { } leftKey
            && ToOperatorMatrixKey(right) is { } rightKey
            && Rules.OperatorMatrix.Instance.TryGetResult(opSymbol, leftKey, rightKey) is { } matrixResult
            && matrixResult.StartsWith(Rules.OperatorMatrix.ErrorPrefix, StringComparison.Ordinal))
        {
            return null;
        }

        return ResolveExactArithmetic(op, left, right, narrowedLeft, narrowedRight) ?? Combine(left, right);
    }

    private static string? TryGetBinaryOperatorSymbol(BinaryExpressionType op) => op switch
    {
        BinaryExpressionType.Add => "+",
        BinaryExpressionType.Subtract => "-",
        BinaryExpressionType.Multiply => "*",
        BinaryExpressionType.Divide => "/",
        BinaryExpressionType.Modulo => "%",
        BinaryExpressionType.BitwiseAnd => "&",
        BinaryExpressionType.BitwiseOr => "|",
        BinaryExpressionType.BitwiseXor => "^",
        _ => null,
    };

    private static string? ToOperatorMatrixKey(SqlType type) => type.Category switch
    {
        SqlTypeCategory.Bit => "BIT",
        SqlTypeCategory.TinyInt => "TINYINT",
        SqlTypeCategory.SmallInt => "SMALLINT",
        SqlTypeCategory.Int => "INT",
        SqlTypeCategory.BigInt => "BIGINT",
        SqlTypeCategory.Money => "MONEY",
        SqlTypeCategory.SmallMoney => "SMALLMONEY",
        SqlTypeCategory.Real => "REAL",
        SqlTypeCategory.Float => "FLOAT",
        SqlTypeCategory.Decimal => "DECIMAL(18,4)",
        SqlTypeCategory.Date => "DATE",
        SqlTypeCategory.DateTime => "DATETIME",
        SqlTypeCategory.SmallDateTime => "SMALLDATETIME",
        SqlTypeCategory.Time => "TIME(7)",
        SqlTypeCategory.DateTime2 => "DATETIME2(7)",
        SqlTypeCategory.DateTimeOffset => "DATETIMEOFFSET(7)",
        SqlTypeCategory.UniqueIdentifier => "UNIQUEIDENTIFIER",
        SqlTypeCategory.Binary => "BINARY(10)",
        SqlTypeCategory.Char => "CHAR(10)",
        SqlTypeCategory.NChar => "NCHAR(10)",
        SqlTypeCategory.VarBinary => type.IsMax ? "VARBINARY(MAX)" : "VARBINARY(10)",
        SqlTypeCategory.VarChar => type.IsMax ? "VARCHAR(MAX)" : "VARCHAR(10)",
        SqlTypeCategory.NVarChar => type.IsMax ? "NVARCHAR(MAX)" : "NVARCHAR(10)",
        _ => null,
    };

    private const int MaxSizedBinaryLength = 8000;

    private const int MaxSizedUnicodeLength = 4000;

    private const int RowVersionConcatenationLength = 40;

    private static bool IsBinaryOrRowVersion(SqlType type) => type.IsBinaryFamily || type.Category == SqlTypeCategory.Timestamp;

    private static SqlType AsConcatenationOperand(SqlType type) =>
        type.Category == SqlTypeCategory.Timestamp ? new SqlType(SqlTypeCategory.VarBinary, Length: RowVersionConcatenationLength) : type;

    private static SqlType ConcatenateBinary(SqlType left, SqlType right)
    {
        var category = left.Category == SqlTypeCategory.Binary && right.Category == SqlTypeCategory.Binary
            ? SqlTypeCategory.Binary
            : SqlTypeCategory.VarBinary;
        if (left.IsMax || right.IsMax)
        {
            return new SqlType(SqlTypeCategory.VarBinary, IsMax: true);
        }

        return left.Length is { } l && right.Length is { } r
            ? new SqlType(category, Length: Math.Min(l + r, MaxSizedBinaryLength))
            : new SqlType(category, LengthKnown: false);
    }

    private static SqlType? ResolveExactArithmetic(
        BinaryExpressionType op,
        SqlType? left,
        SqlType? right,
        SqlType? narrowedLeft = null,
        SqlType? narrowedRight = null)
    {
        if (op is not (BinaryExpressionType.Add or BinaryExpressionType.Subtract or BinaryExpressionType.Multiply or BinaryExpressionType.Divide or BinaryExpressionType.Modulo))
        {
            return null;
        }

        if (left?.Category != SqlTypeCategory.Decimal && right?.Category != SqlTypeCategory.Decimal)
        {
            return null;
        }

        if (left?.Category == SqlTypeCategory.Decimal && TakesDecimalOperandShape(right))
        {
            right = left;
        }
        else if (right?.Category == SqlTypeCategory.Decimal && TakesDecimalOperandShape(left))
        {
            left = right;
        }

        if (left?.Category == SqlTypeCategory.Decimal && narrowedRight is not null)
        {
            right = narrowedRight;
        }

        if (right?.Category == SqlTypeCategory.Decimal && narrowedLeft is not null)
        {
            left = narrowedLeft;
        }

        if (ExactNumericPrecisionScale(left) is not { } l || ExactNumericPrecisionScale(right) is not { } r)
        {
            return null;
        }

        var (p1, s1) = l;
        var (p2, s2) = r;
        return CombineDecimalFacets(op, p1, s1, p2, s2);
    }

    internal static SqlType CombineDecimalFacets(BinaryExpressionType op, int p1, int s1, int p2, int s2)
    {
        int unboundedPrecision;
        int unboundedScale;
        switch (op)
        {
            case BinaryExpressionType.Add:
            case BinaryExpressionType.Subtract:
                unboundedScale = Math.Max(s1, s2);
                unboundedPrecision = unboundedScale + Math.Max(p1 - s1, p2 - s2) + 1;
                break;
            case BinaryExpressionType.Multiply:
                unboundedPrecision = p1 + p2 + 1;
                unboundedScale = s1 + s2;
                break;
            case BinaryExpressionType.Modulo:
                unboundedScale = Math.Max(s1, s2);
                unboundedPrecision = Math.Min(p1 - s1, p2 - s2) + unboundedScale;
                break;
            default:
                unboundedScale = Math.Max(6, s1 + p2 + 1);
                unboundedPrecision = p1 - s1 + s2 + unboundedScale;
                break;
        }

        if (unboundedPrecision <= 38)
        {
            return new SqlType(SqlTypeCategory.Decimal, Precision: unboundedPrecision, Scale: unboundedScale);
        }

        var integralDigits = unboundedPrecision - unboundedScale;
        var finalScale = op is BinaryExpressionType.Add or BinaryExpressionType.Subtract
            ? Math.Min(unboundedScale, Math.Max(0, 39 - integralDigits))
            : Math.Min(unboundedScale, Math.Max(6, 38 - integralDigits));

        return new SqlType(SqlTypeCategory.Decimal, Precision: 38, Scale: finalScale);
    }

    private static bool TakesDecimalOperandShape(SqlType? type) =>
        type is { Category: SqlTypeCategory.Bit } || type is { IsStringFamily: true } || type is { IsBinaryFamily: true };

    private static SqlType? MergeExactNumericPrecisionScale(SqlTypeCategory winnerCategory, SqlType left, SqlType right)
    {
        if (winnerCategory != SqlTypeCategory.Decimal)
        {
            return null;
        }

        if (ExactNumericPrecisionScale(left) is not { } l || ExactNumericPrecisionScale(right) is not { } r)
        {
            return null;
        }

        var (p1, s1) = l;
        var (p2, s2) = r;

        var unboundedScale = Math.Max(s1, s2);
        var unboundedPrecision = unboundedScale + Math.Max(p1 - s1, p2 - s2);

        if (unboundedPrecision <= 38)
        {
            return new SqlType(SqlTypeCategory.Decimal, Precision: unboundedPrecision, Scale: unboundedScale);
        }

        var integralDigits = unboundedPrecision - unboundedScale;
        var finalScale = Math.Min(unboundedScale, Math.Max(0, 38 - integralDigits));

        return new SqlType(SqlTypeCategory.Decimal, Precision: 38, Scale: finalScale);
    }

    private static (int Precision, int Scale)? ExactNumericPrecisionScale(SqlType? type) =>
        type?.ExactNumericFacets();

    private static SqlType? MergeTemporalScale(SqlTypeCategory winnerCategory, SqlType left, SqlType right)
    {
        if (winnerCategory is not (SqlTypeCategory.Time or SqlTypeCategory.DateTime2 or SqlTypeCategory.DateTimeOffset))
        {
            return null;
        }

        if (ImpliedFractionalScale(left) is not { } l || ImpliedFractionalScale(right) is not { } r)
        {
            return null;
        }

        return new SqlType(winnerCategory, Scale: Math.Max(l, r));
    }

    private static int? ImpliedFractionalScale(SqlType type) => type.Category switch
    {
        SqlTypeCategory.Date or SqlTypeCategory.SmallDateTime => 0,
        SqlTypeCategory.DateTime => 3,
        SqlTypeCategory.Time or SqlTypeCategory.DateTime2 or SqlTypeCategory.DateTimeOffset => type.Scale,
        _ => null,
    };

    private static SqlType? CombineStringConcat(SqlType left, SqlType right, bool forceVariableLength = false)
    {
        if (!IsSizedCharacterCategory(left.Category) || !IsSizedCharacterCategory(right.Category))
        {
            return left.Category == right.Category ? ConcatenateSameCategory(left, right, left.Category) : Combine(left, right);
        }

        var unicode = left.Category is SqlTypeCategory.NChar or SqlTypeCategory.NVarChar
            || right.Category is SqlTypeCategory.NChar or SqlTypeCategory.NVarChar;
        var variable = forceVariableLength
            || left.Category is SqlTypeCategory.VarChar or SqlTypeCategory.NVarChar
            || right.Category is SqlTypeCategory.VarChar or SqlTypeCategory.NVarChar;
        var category = (unicode, variable) switch
        {
            (true, true) => SqlTypeCategory.NVarChar,
            (true, false) => SqlTypeCategory.NChar,
            (false, true) => SqlTypeCategory.VarChar,
            _ => SqlTypeCategory.Char,
        };

        return ConcatenateSameCategory(left, right, category);
    }

    private static bool IsSizedCharacterCategory(SqlTypeCategory category) =>
        category is SqlTypeCategory.Char or SqlTypeCategory.VarChar or SqlTypeCategory.NChar or SqlTypeCategory.NVarChar;

    private static SqlType? ConcatenateSameCategory(SqlType left, SqlType right, SqlTypeCategory category)
    {
        var isUnicode = IsUnicodeCategory(category);
        if (IsAmbiguousCollationConflict(left.Collation, right.Collation, isUnicode))
        {
            return null;
        }

        var collation = DominantCollation(left.Collation, right.Collation);
        if (left.IsMax || right.IsMax)
        {
            return new SqlType(category, Collation: collation, IsMax: true);
        }

        if (left.Length is not { } l || right.Length is not { } r)
        {
            return new SqlType(category, Collation: collation, LengthKnown: false);
        }

        var maxWidth = IsUnicodeCategory(category) ? MaxSizedUnicodeLength : MaxSizedBinaryLength;
        return new SqlType(category, Length: Math.Min(l + r, maxWidth), Collation: collation);
    }

    private static SqlType? CombineCase(
        IEnumerable<WhenClause> whenClauses, ScalarExpression? elseExpression, Func<ScalarExpression, SqlType?> resolveLeaf, IReadOnlyDictionary<string, SqlType>? typeAliases)
    {
        var branches = whenClauses.Select(w => w.ThenExpression);
        if (elseExpression is not null)
        {
            branches = branches.Append(elseExpression);
        }

        return CombineBranches(branches, resolveLeaf, typeAliases);
    }

    private static SqlType? TryNarrowIntegerLiteralToDecimal(ScalarExpression? expression)
    {
        var current = expression;
        while (current is not null)
        {
            switch (current)
            {
                case ParenthesisExpression paren:
                    current = paren.Expression;
                    break;
                case UnaryExpression { UnaryExpressionType: UnaryExpressionType.Positive or UnaryExpressionType.Negative } unary:
                    current = unary.Expression;
                    break;
                case IntegerLiteral literal when int.TryParse(literal.Value, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out _):
                    return new SqlType(SqlTypeCategory.Decimal, Precision: Math.Max(literal.Value.TrimStart('0').Length, 1), Scale: 0);
                default:
                    return null;
            }
        }

        return null;
    }

    private static SqlType? CombineBranches(
        IEnumerable<ScalarExpression> branches, Func<ScalarExpression, SqlType?> resolveLeaf, IReadOnlyDictionary<string, SqlType>? typeAliases)
    {
        var resolved = new List<(ScalarExpression Expression, SqlType? Type)>();
        foreach (var branch in branches)
        {
            if (branch is NullLiteral)
            {
                continue;
            }

            resolved.Add((branch, Resolve(branch, resolveLeaf, typeAliases)));
        }

        return MergeBranchTypes(resolved);
    }

    public static SqlType? MergeBranchTypes(IEnumerable<(ScalarExpression Expression, SqlType? Type)> branches)
    {
        var list = branches as IList<(ScalarExpression Expression, SqlType? Type)> ?? branches.ToList();
        var hasDecimal = list.Any(b => b.Type is { Category: SqlTypeCategory.Decimal });
        if (!hasDecimal)
        {
            return CombineAll(list.Select(b => b.Type));
        }

        return CombineAll(list.Select(b => TryNarrowIntegerLiteralToDecimal(b.Expression) ?? b.Type));
    }

    public static SqlType? MergeBranchTypes(IEnumerable<SqlType?> branchTypes) => CombineAll(branchTypes);

    internal static SqlType? MergeCompatibleBranchTypes(SqlType left, SqlType right) =>
        Rules.ConversionModel.Compare(left, right, null) is { ImplicitConversionFails: true }
            ? null
            : Combine(left, right);

    private static SqlType? CombineAll(IEnumerable<SqlType?> branchTypes)
    {
        SqlType? result = null;
        var first = true;

        foreach (var branchType in branchTypes)
        {
            if (branchType is null)
            {
                return null;
            }

            result = first ? branchType : Combine(result, branchType);
            first = false;
        }

        return result;
    }

    internal static SqlType? CombineTypes(SqlType? left, SqlType? right) => Combine(left, right);

    private static SqlType? Combine(SqlType? left, SqlType? right)
    {
        if (left is null || right is null)
        {
            return null;
        }

        return left.Category == right.Category
            ? CombineSameCategory(left, right)
            : CombineDifferentCategory(left, right);
    }

    private static SqlType? CombineSameCategory(SqlType left, SqlType right) =>
        left.IsStringFamily || left.IsBinaryFamily
            ? CombineSameCategoryStrings(left, right)
            : MergeExactNumericPrecisionScale(left.Category, left, right) ?? MergeTemporalScale(left.Category, left, right) ?? left;

    private static SqlType? CombineDifferentCategory(SqlType left, SqlType right)
    {
        var winner = ConversionModel.PrecedenceRank(left.Category) >= ConversionModel.PrecedenceRank(right.Category) ? left : right;
        var loser = ReferenceEquals(winner, left) ? right : left;
        var winnerCategory = IsFixedLengthStringOrBinary(winner.Category) && IsVariableLengthStringOrBinary(loser.Category)
            ? VariableLengthCounterpart(winner.Category)
            : winner.Category;

        if (winner.IsBinaryFamily && loser.IsBinaryFamily)
        {
            return MergeBinaryLength(winnerCategory, left, right);
        }

        if (!winner.IsStringFamily)
        {
            return MergeExactNumericPrecisionScale(winnerCategory, left, right)
                ?? MergeTemporalScale(winnerCategory, left, right)
                ?? winner;
        }

        if (!loser.IsStringFamily)
        {
            return MergeNonStringLoser(winner, loser, winnerCategory);
        }

        return CombineStrings(winnerCategory, left, right);
    }

    private static SqlType MergeNonStringLoser(SqlType winner, SqlType loser, SqlTypeCategory winnerCategory)
    {
        if (loser.IsMax)
        {
            return winner with { Category = winnerCategory, IsMax = true, Length = null };
        }

        return loser.IsBinaryFamily && winner.Length is { } winnerLength && loser.Length is { } loserLength
            ? winner with { Category = winnerCategory, Length = CapUnicodeLength(winnerCategory, Math.Max(winnerLength, loserLength)) }
            : winner with { Category = winnerCategory };
    }

    private static SqlType? CombineStrings(SqlTypeCategory category, SqlType left, SqlType right)
    {
        if (IsAmbiguousCollationConflict(left.Collation, right.Collation, IsUnicodeCategory(category)))
        {
            return null;
        }

        var collation = DominantCollation(left.Collation, right.Collation);
        if (left.IsMax || right.IsMax)
        {
            return new SqlType(category, Collation: collation, IsMax: true);
        }

        var length = LongerKnownLength(left, right) is { } longer ? CapUnicodeLength(category, longer) : (int?)null;
        return new SqlType(category, Length: length, Collation: collation, LengthKnown: length is not null);
    }

    private static bool IsUnicodeCategory(SqlTypeCategory category) =>
        category is SqlTypeCategory.NChar or SqlTypeCategory.NVarChar;

    private static int CapUnicodeLength(SqlTypeCategory category, int length) =>
        IsUnicodeCategory(category) ? Math.Min(length, MaxSizedUnicodeLength) : length;

    private static int? LongerKnownLength(SqlType left, SqlType right) =>
        left.Length is { } l && right.Length is { } r ? Math.Max(l, r) : null;

    private static bool IsFixedLengthStringOrBinary(SqlTypeCategory category) =>
        category is SqlTypeCategory.Binary or SqlTypeCategory.Char or SqlTypeCategory.NChar;

    private static bool IsVariableLengthStringOrBinary(SqlTypeCategory category) =>
        category is SqlTypeCategory.VarBinary or SqlTypeCategory.VarChar or SqlTypeCategory.NVarChar;

    private static SqlTypeCategory VariableLengthCounterpart(SqlTypeCategory category) => category switch
    {
        SqlTypeCategory.Binary => SqlTypeCategory.VarBinary,
        SqlTypeCategory.Char => SqlTypeCategory.VarChar,
        SqlTypeCategory.NChar => SqlTypeCategory.NVarChar,
        _ => category,
    };

    private static SqlType? CombineSameCategoryStrings(SqlType left, SqlType right) =>
        CombineStrings(left.Category, left, right);

    private static SqlType MergeBinaryLength(SqlTypeCategory winnerCategory, SqlType left, SqlType right)
    {
        if (left.IsMax || right.IsMax)
        {
            return new SqlType(winnerCategory, IsMax: true);
        }

        var length = LongerKnownLength(left, right);
        return new SqlType(winnerCategory, Length: length, LengthKnown: length is not null);
    }

    internal static bool IsAmbiguousCollationConflict(Collation? left, Collation? right, bool isUnicode = false) =>
        left is not null && right is not null
        && !left.EqualsForType(right, isUnicode)
        && left.CoercibilityRank == right.CoercibilityRank;

    internal static Collation? DominantCollation(Collation? left, Collation? right)
    {
        if (left is null)
        {
            return right;
        }

        if (right is null)
        {
            return left;
        }

        if (left.CoercibilityRank != right.CoercibilityRank)
        {
            return left.CoercibilityRank > right.CoercibilityRank ? left : right;
        }

        return left;
    }
}
