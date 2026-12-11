using Microsoft.SqlServer.TransactSql.ScriptDom;
using SilentScan.Core.Parsing;
using SilentScan.Core.TypeInference;
using ColumnFacts = SilentScan.Core.Predicates.Normalization.PredicateSurvivalAnalyzer.ColumnFacts;

namespace SilentScan.Core.Predicates.Normalization;

internal enum NumericComparison
{
    Exact,
    Approximate,
    Converting,
    ApproximateColumn,
}

internal static class ComparedOperand
{
    private const decimal ApproximateTolerance = 0.000001m;

    private static readonly HashSet<string> VaryingFunctions = new(StringComparer.OrdinalIgnoreCase)
    {
        "NEWID", "CRYPT_GEN_RANDOM", "ENCRYPTBYKEY", "ENCRYPTBYPASSPHRASE", "ENCRYPTBYCERT", "ENCRYPTBYASYMKEY", "PWDENCRYPT",
    };

    private static readonly HashSet<string> ExactFunctions = new(StringComparer.OrdinalIgnoreCase)
    {
        "ASCII", "BINARY_CHECKSUM", "BIT_COUNT", "CHARINDEX", "CHECKSUM", "DATALENGTH", "DATEDIFF", "DATEDIFF_BIG",
        "DATEPART", "DAY", "DIFFERENCE", "EDIT_DISTANCE", "EDIT_DISTANCE_SIMILARITY", "ISDATE", "ISJSON",
        "ISNUMERIC", "JARO_WINKLER_SIMILARITY", "JSON_CONTAINS", "JSON_PATH_EXISTS", "LEN", "MONTH", "PATINDEX",
        "REGEXP_COUNT", "REGEXP_INSTR", "UNICODE", "YEAR",
    };

    private static readonly HashSet<string> ApproximateFunctions = new(StringComparer.OrdinalIgnoreCase)
    {
        "ACOS", "ASIN", "ATAN", "ATN2", "COS", "COT", "EXP", "JARO_WINKLER_DISTANCE", "LOG", "LOG10", "PI", "RAND",
        "SIN", "SQRT", "SQUARE", "TAN", "VECTOR_DISTANCE", "VECTOR_NORM",
    };

    private static readonly HashSet<string> FirstArgumentNumberFunctions = new(StringComparer.OrdinalIgnoreCase)
    {
        "ABS", "CEILING", "DEGREES", "FLOOR", "ISNULL", "POWER", "RADIANS", "ROUND", "SIGN",
    };

    private static readonly HashSet<string> NullKeepingFunctions = new(StringComparer.OrdinalIgnoreCase)
    {
        "ABS", "ASCII", "BASE64_DECODE", "BASE64_ENCODE", "BINARY_CHECKSUM", "BIT_COUNT", "CEILING", "CHAR",
        "CHARINDEX", "CHECKSUM", "COMPRESS", "DATALENGTH", "DATEADD", "DATENAME", "DATEPART", "DATETRUNC", "DAY",
        "DECOMPRESS", "DEGREES", "EOMONTH", "EXP", "FLOOR", "FORMAT", "GET_BIT", "HASHBYTES", "ISNULL", "ISNUMERIC",
        "JSON_MODIFY", "JSON_PATH_EXISTS", "JSON_QUERY", "JSON_VALUE", "LEFT", "LEFT_SHIFT", "LEN", "LOG", "LOG10",
        "LOWER", "LTRIM", "MONTH", "NCHAR", "PARSENAME", "PATINDEX", "PI", "POWER", "QUOTENAME", "RADIANS",
        "REGEXP_COUNT", "REGEXP_INSTR", "REGEXP_LIKE", "REGEXP_REPLACE", "REGEXP_SUBSTR", "REPLACE", "REPLICATE",
        "REVERSE", "RIGHT", "RIGHT_SHIFT", "ROUND", "RTRIM", "SET_BIT", "SIGN", "SOUNDEX", "SPACE", "SQRT",
        "SQUARE", "STRING_ESCAPE", "STUFF", "SUBSTRING", "TRANSLATE", "TRIM", "UNICODE", "UNISTR", "UPPER", "YEAR",
    };

    private static readonly HashSet<string> TextKeepingFunctions = new(StringComparer.OrdinalIgnoreCase)
    {
        "ISNULL", "LOWER", "LTRIM", "REGEXP_REPLACE", "REGEXP_SUBSTR", "REPLACE", "REPLICATE",
        "REVERSE", "RTRIM", "STUFF", "SUBSTRING", "TRANSLATE", "TRIM", "UNISTR", "UPPER",
    };

    public static bool ComparesNumbersByConversion(SqlType? type) =>
        type is not null && !type.IsNumericFamily && type.Category is not (SqlTypeCategory.Bit or SqlTypeCategory.SqlVariant);

    public static bool CanDifferBetweenEvaluations(ScalarExpression expression)
    {
        var finder = new VaryingValueFinder();
        expression.Accept(finder);
        return finder.Found;
    }

    public static ColumnFacts FactsOf(
        ScalarExpression operand, ColumnReferenceExpression column, Func<ColumnReferenceExpression, ColumnFacts> resolveColumnFacts)
    {
        var facts = resolveColumnFacts(column);
        if (operand is ColumnReferenceExpression)
        {
            return facts;
        }

        var keepsText = KeepsText(operand);
        return facts with
        {
            IsNotNull = facts.IsNotNull == true && !KeepsNotNull(operand) ? null : facts.IsNotNull,
            CollationGuaranteesDistinctLiterals = keepsText ? facts.CollationGuaranteesDistinctLiterals : null,
            CollationGuaranteesDistinctAsciiLiterals = keepsText && facts.CollationGuaranteesDistinctAsciiLiterals,
            LikeAgreesWithAsciiEquality = false,
            ValueType = ValueTypeOf(operand, facts.ValueType),
        };
    }

    private static SqlType? ValueTypeOf(ScalarExpression operand, SqlType? columnType) => operand switch
    {
        ParenthesisExpression parenthesis => ValueTypeOf(parenthesis.Expression, columnType),
        CastCall cast => SqlTypeReferenceResolver.Resolve(cast.DataType, columnCollation: null, typeAliases: null),
        ConvertCall convert => SqlTypeReferenceResolver.Resolve(convert.DataType, columnCollation: null, typeAliases: null),
        _ => columnType is { IsStringFamily: true } && KeepsText(operand) ? columnType : null,
    };

    public static NumericComparison ComparisonOf(
        ScalarExpression expression, Func<ColumnReferenceExpression, ColumnFacts> resolveColumnFacts) => expression switch
    {
        ColumnReferenceExpression column => ComparisonOfColumn(resolveColumnFacts(column)),
        IntegerLiteral or NumericLiteral or MoneyLiteral => NumericComparison.Exact,
        RealLiteral => NumericComparison.Approximate,
        ParenthesisExpression parenthesis => ComparisonOf(parenthesis.Expression, resolveColumnFacts),
        UnaryExpression unary => ComparisonOf(unary.Expression, resolveColumnFacts),
        BinaryExpression binary => Weakest(
            ComparisonOf(binary.FirstExpression, resolveColumnFacts), ComparisonOf(binary.SecondExpression, resolveColumnFacts)),
        CastCall cast => ComparisonOfConversion(cast.DataType, cast.Parameter, resolveColumnFacts),
        ConvertCall convert => ComparisonOfConversion(convert.DataType, convert.Parameter, resolveColumnFacts),
        FunctionCall { CallTarget: null } function => ComparisonOfFunction(function, resolveColumnFacts),
        _ => NumericComparison.Converting,
    };

    public static IReadOnlyList<T> TrustedNumbers<T>(
        IReadOnlyList<T> constraints, Func<T, decimal> value, Func<T, bool> isInteger, NumericComparison comparison)
    {
        if (comparison == NumericComparison.Exact)
        {
            return constraints;
        }

        IReadOnlyList<T> candidates = comparison == NumericComparison.Converting ? [.. constraints.Where(isInteger)] : constraints;
        return NumericLiteralFolding.HoldsNearlyEqualValues(candidates.Select(value), ApproximateTolerance) ? [] : candidates;
    }

    private static NumericComparison ComparisonOfColumn(ColumnFacts facts)
    {
        if (facts.IsApproximateNumeric)
        {
            return NumericComparison.ApproximateColumn;
        }

        if (facts.ComparesNumbersByConversion)
        {
            return NumericComparison.Converting;
        }

        return facts.ComparesNumbersApproximately ? NumericComparison.Approximate : NumericComparison.Exact;
    }

    private static NumericComparison Weakest(NumericComparison first, NumericComparison second) => first > second ? first : second;

    private static NumericComparison ComparisonOfConversion(
        DataTypeReference target, ScalarExpression source, Func<ColumnReferenceExpression, ColumnFacts> resolveColumnFacts)
    {
        var converted = SqlTypeReferenceResolver.Resolve(target, columnCollation: null, typeAliases: null) switch
        {
            { Category: SqlTypeCategory.Real or SqlTypeCategory.Float } => NumericComparison.Approximate,
            { } type when type.IsNumericFamily || type.Category == SqlTypeCategory.Bit => NumericComparison.Exact,
            _ => NumericComparison.Converting,
        };
        return converted != NumericComparison.Converting && ComparisonOf(source, resolveColumnFacts) == NumericComparison.ApproximateColumn
            ? NumericComparison.ApproximateColumn
            : converted;
    }

    private static NumericComparison ComparisonOfFunction(
        FunctionCall function, Func<ColumnReferenceExpression, ColumnFacts> resolveColumnFacts)
    {
        var name = function.FunctionName.Value;
        if (ExactFunctions.Contains(name))
        {
            return NumericComparison.Exact;
        }

        if (ApproximateFunctions.Contains(name))
        {
            return NumericComparison.Approximate;
        }

        return FirstArgumentNumberFunctions.Contains(name) && function.Parameters.Count > 0
            ? ComparisonOf(function.Parameters[0], resolveColumnFacts)
            : NumericComparison.Converting;
    }

    private static bool KeepsNotNull(ScalarExpression expression) => expression switch
    {
        ColumnReferenceExpression => true,
        NullLiteral => false,
        Literal => true,
        ParenthesisExpression parenthesis => KeepsNotNull(parenthesis.Expression),
        UnaryExpression unary => KeepsNotNull(unary.Expression),
        BinaryExpression binary => KeepsNotNull(binary.FirstExpression) && KeepsNotNull(binary.SecondExpression),
        CastCall cast => KeepsNotNull(cast.Parameter),
        ConvertCall convert => KeepsNotNull(convert.Parameter),
        FunctionCall { CallTarget: null } function =>
            NullKeepingFunctions.Contains(function.FunctionName.Value) && function.Parameters.All(KeepsNotNull),
        _ => false,
    };

    private static bool KeepsText(ScalarExpression expression) => expression switch
    {
        ColumnReferenceExpression { Collation: null } => true,
        PrimaryExpression { Collation: not null } => false,
        ParenthesisExpression parenthesis => KeepsText(parenthesis.Expression),
        BinaryExpression { BinaryExpressionType: BinaryExpressionType.Add, SecondExpression: StringLiteral } binary =>
            KeepsText(binary.FirstExpression),
        BinaryExpression { BinaryExpressionType: BinaryExpressionType.Add, FirstExpression: StringLiteral } binary =>
            KeepsText(binary.SecondExpression),
        CastCall cast => IsText(cast.DataType) && KeepsText(cast.Parameter),
        ConvertCall convert => IsText(convert.DataType) && KeepsText(convert.Parameter),
        FunctionCall { CallTarget: null, Parameters.Count: > 0 } function =>
            TextKeepingFunctions.Contains(function.FunctionName.Value) && KeepsText(function.Parameters[0]),
        _ => false,
    };

    private static bool IsText(DataTypeReference type) =>
        SqlTypeReferenceResolver.Resolve(type, columnCollation: null, typeAliases: null) is { IsStringFamily: true };

    private sealed class VaryingValueFinder : TSqlFragmentVisitor
    {
        public bool Found { get; private set; }

        public override void Visit(FunctionCall node) =>
            Found |= node.CallTarget is not null
                || VaryingFunctions.Contains(node.FunctionName.Value)
                || node.Parameters.Count == 0 && string.Equals(node.FunctionName.Value, "RAND", StringComparison.OrdinalIgnoreCase);

        public override void Visit(ScalarSubquery node) => Found = true;
    }
}
