using Microsoft.SqlServer.TransactSql.ScriptDom;
using SilentScan.Core.Catalog;
using SilentScan.Core.Optimizer.Algebrizer;
using SilentScan.Core.Optimizer.Ir;
using SilentScan.Core.Parsing;
using SilentScan.Core.TypeInference;
using Xunit;

namespace SilentScan.Tests.Unit;

internal static class ScalarDerivationFixture
{
    private const string Schema =
        "CREATE TABLE dbo.T (flag bit NULL, small smallint NULL, number int NULL, keyed int NOT NULL, amount numeric(18,6) NULL, " +
        "approximate float NULL, day date NULL, moment datetime NULL, clock time(3) NULL, narrow varchar(20) NULL, fixedText char(10) NOT NULL, " +
        "wide nvarchar(20) NULL, large varchar(max) NULL, legacy text NULL, bytes varbinary(20) NULL, document xml NULL, anything sql_variant NULL);";

    public static (DerivedScalarType Derived, IReadOnlyList<EngineError> Raised) Derive(string expression, bool predicate = false)
    {
        var catalog = CatalogBuilder.Build([SqlScriptParser.ParseText("schema.sql", Schema)]);
        var parsed = SqlScriptParser.ParseText("query.sql", predicate ? $"SELECT 1 AS one FROM dbo.T WHERE {expression};" : $"SELECT {expression} AS result FROM dbo.T;");
        var select = (SelectStatement)((TSqlScript)parsed.Fragment!).Batches[0].Statements[0];
        var bound = SqlAlgebrizer.Bind(select, catalog);
        var session = BindSession.For(catalog);
        var derived = ScalarTypeBinder.DeriveType(predicate ? Filtered(bound.Root) : Projected(bound.Root, bound.ColRefs), bound.ColRefs, session);
        return (derived, session.Errors.Raised);
    }

    private static ScalarOp Filtered(RelOp root) => root switch
    {
        RelSelect select => select.Predicate,
        RelProject project => Filtered(project.Child),
        _ => throw new NotSupportedException(root.GetType().Name),
    };

    private static ScalarOp Projected(RelOp root, ColRefTable columns) => root switch
    {
        RelProject { Assignments.Count: > 0 } project => project.Assignments[^1].Expression,
        RelProject project => columns.Get(project.OutputCols[0]).DefiningExpression ?? new ScaColRef(project.OutputCols[0]),
        _ => throw new NotSupportedException(root.GetType().Name),
    };
}

public sealed class BoundScalarDerivationTests
{
    [Theory]
    [InlineData("day + day", 8117, 1)]
    [InlineData("flag + flag", 402, 1)]
    [InlineData("day & number", 402, 1)]
    [InlineData("small * day", 206, 2)]
    [InlineData("CHAR(day)", 206, 2)]
    [InlineData("amount & amount", 8117, 1)]
    [InlineData("flag & amount", 402, 1)]
    [InlineData("CAST(day AS int)", 529, 1)]
    [InlineData("CAST(number AS date)", 529, 1)]
    [InlineData("-narrow", 8117, 1)]
    [InlineData("~approximate", 8117, 1)]
    [InlineData("~narrow", 8117, 1)]
    [InlineData("CASE WHEN flag = 1 THEN NULL ELSE NULL END", 8133, 1)]
    [InlineData("COALESCE(NULL, NULL)", 4127, 1)]
    [InlineData("NULLIF(NULL, number)", 4151, 1)]
    [InlineData("CASE WHEN flag = 1 THEN day ELSE number END", 206, 2)]
    [InlineData("COALESCE(day, amount)", 206, 2)]
    public void Refused_expression_reports_the_error(string expression, int number, int state)
    {
        var (derived, raised) = ScalarDerivationFixture.Derive(expression);

        Assert.True(derived.Refused);
        Assert.Equal(number, derived.ErrorNumber);
        if (state != 0)
        {
            Assert.Equal(state, raised[0].State);
            Assert.Equal(16, raised[0].Severity);
        }
    }

    [Theory]
    [InlineData("day = flag", 206, 2)]
    [InlineData("flag = day", 206, 2)]
    [InlineData("flag = document", 206, 2)]
    [InlineData("document = document", 305, 0)]
    public void Refused_comparison_reports_the_error(string predicate, int number, int state)
    {
        var (derived, raised) = ScalarDerivationFixture.Derive(predicate, predicate: true);

        Assert.True(derived.Refused);
        Assert.Equal(number, derived.ErrorNumber);
        if (state != 0)
        {
            Assert.Equal(state, raised[0].State);
        }
    }

    [Theory]
    [InlineData("number + number", SqlTypeCategory.Int)]
    [InlineData("number & number", SqlTypeCategory.Int)]
    [InlineData("CAST(number AS datetime)", SqlTypeCategory.DateTime)]
    [InlineData("CAST(NULL AS date)", SqlTypeCategory.Date)]
    [InlineData("-number", SqlTypeCategory.Int)]
    [InlineData("-small", SqlTypeCategory.SmallInt)]
    [InlineData("~flag", SqlTypeCategory.Bit)]
    [InlineData("~small", SqlTypeCategory.SmallInt)]
    [InlineData("+narrow", SqlTypeCategory.VarChar)]
    [InlineData("-2147483648", SqlTypeCategory.Int)]
    [InlineData("-1.5", SqlTypeCategory.Decimal)]
    [InlineData("-(1.5)", SqlTypeCategory.Decimal)]
    [InlineData("CASE WHEN flag = 1 THEN NULL ELSE number END", SqlTypeCategory.Int)]
    [InlineData("CASE flag WHEN 1 THEN small ELSE number END", SqlTypeCategory.Int)]
    [InlineData("IIF(flag = 1, small, approximate)", SqlTypeCategory.Float)]
    [InlineData("COALESCE(small, number)", SqlTypeCategory.Int)]
    [InlineData("NULLIF(small, number)", SqlTypeCategory.SmallInt)]
    [InlineData("NULL", SqlTypeCategory.Int)]
    [InlineData("ISNULL(NULL, NULL)", SqlTypeCategory.Int)]
    [InlineData("COALESCE(day, moment)", SqlTypeCategory.DateTime)]
    public void Accepted_expression_has_the_derived_type(string expression, SqlTypeCategory category)
    {
        var (derived, raised) = ScalarDerivationFixture.Derive(expression);

        Assert.False(derived.Refused);
        Assert.Null(derived.Unsupported);
        Assert.Empty(raised);
        Assert.Equal(category, derived.Type!.Category);
    }

    [Theory]
    [InlineData("COALESCE(narrow, wide)", SqlTypeCategory.NVarChar, 20)]
    [InlineData("COALESCE(fixedText, narrow)", SqlTypeCategory.VarChar, 20)]
    [InlineData("COALESCE(fixedText, fixedText)", SqlTypeCategory.Char, 10)]
    [InlineData("CASE WHEN flag = 1 THEN 'ab' ELSE 'abcd' END", SqlTypeCategory.VarChar, 4)]
    public void Character_results_combine_lengths(string expression, SqlTypeCategory category, int length)
    {
        var type = ScalarDerivationFixture.Derive(expression).Derived.Type!;

        Assert.Equal(category, type.Category);
        Assert.Equal(length, type.Length);
    }

    [Theory]
    [InlineData("COALESCE(narrow, large)")]
    [InlineData("COALESCE(large, narrow)")]
    [InlineData("COALESCE(legacy, narrow)")]
    public void Unlimited_input_gives_an_unlimited_result(string expression)
    {
        var type = ScalarDerivationFixture.Derive(expression).Derived.Type!;

        Assert.True(type.IsMax || type.Category == SqlTypeCategory.Text);
    }

    [Theory]
    [InlineData("COALESCE(amount, number)", 18, 6)]
    [InlineData("COALESCE(number, amount)", 18, 6)]
    [InlineData("CASE WHEN flag = 1 THEN 1.5 ELSE 100 END", 4, 1)]
    public void Numeric_results_combine_precision_and_scale(string expression, int precision, int scale)
    {
        var type = ScalarDerivationFixture.Derive(expression).Derived.Type!;

        Assert.Equal(SqlTypeCategory.Decimal, type.Category);
        Assert.Equal(precision, type.Precision);
        Assert.Equal(scale, type.Scale);
    }

    [Fact]
    public void Column_conversion_that_must_be_explicit_names_the_column()
    {
        var (derived, raised) = ScalarDerivationFixture.Derive("CHAR(moment)");

        Assert.Equal(260, derived.ErrorNumber);
        Assert.Equal(3, raised[0].State);
        Assert.Equal(["datetime", "int", "dbo.T", "moment"], raised[0].Arguments.Select(argument => argument?.ToString()));
    }

    [Fact]
    public void Operator_that_no_rule_matches_names_the_types_and_the_operator()
    {
        var raised = ScalarDerivationFixture.Derive("flag & amount").Raised;

        Assert.Equal(["bit", "decimal", "'&'"], raised[0].Arguments.Select(argument => argument?.ToString()));
    }
}

public sealed class ExplicitConvertStyleTests
{
    private static (bool Derived, IReadOnlyList<EngineError> Raised) Derive(byte styleType)
    {
        var session = BindSession.For(CatalogBuilder.Build([SqlScriptParser.ParseText("schema.sql", "CREATE TABLE dbo.T (number int);")]));
        var derivation = new ScalarDerivation(session);
        BoundExpression Constant(byte xvt) =>
            new(new BoundConstant(derivation.Arena, TypeInfoConstruction.Init(xvt), new RuleConstant(false, false, 1), 0));
        var target = TypeInfoConstruction.Init(TdsTypeCode.SqlInt);
        var node = new BoundExpression(new BoundConvert(derivation.Arena, target, 0, 0, 0), [Constant(TdsTypeCode.SqlInt), Constant(styleType)]);
        return (derivation.DeriveExplicitConversion(node, true), session.Errors.Raised);
    }

    [Theory]
    [InlineData(TdsTypeCode.TinyInt)]
    [InlineData(TdsTypeCode.SmallInt)]
    [InlineData(TdsTypeCode.SqlInt)]
    [InlineData(TdsTypeCode.BigInt)]
    public void Integer_style_is_accepted(byte styleType) => Assert.True(Derive(styleType).Derived);

    [Fact]
    public void Other_style_type_reports_and_keeps_deriving()
    {
        var (derived, raised) = Derive(TdsTypeCode.SqlFloat);

        Assert.True(derived);
        Assert.Equal(8116, raised[0].Number);
        Assert.Equal(["float", "3", "convert"], raised[0].Arguments.Select(argument => argument?.ToString()));
    }
}

public sealed class UnionTypeTests
{
    private static TypeInfo Character(byte xvt, int length) => TypeInfoConstruction.Init(xvt) with { Length = (ushort)length };

    [Theory]
    [InlineData(TdsTypeCode.SqlInt, TdsTypeCode.BigInt, -1)]
    [InlineData(TdsTypeCode.BigInt, TdsTypeCode.SqlInt, 1)]
    [InlineData(TdsTypeCode.SqlInt, TdsTypeCode.SqlInt, 0)]
    public void Comparison_orders_by_rank(byte first, byte second, int expected) =>
        Assert.Equal(expected, UnionType.Compare(TypeInfoConstruction.Init(first), TypeInfoConstruction.Init(second)));

    [Theory]
    [InlineData(5, 10, -1)]
    [InlineData(10, 5, 1)]
    [InlineData(5, 5, 0)]
    public void Comparison_of_equal_rank_strings_orders_by_length(int first, int second, int expected) =>
        Assert.Equal(expected, UnionType.Compare(Character(TdsTypeCode.VarChar, first), Character(TdsTypeCode.VarChar, second)));

    [Theory]
    [InlineData(true, TypeInfo.UnlimitedLength)]
    [InlineData(false, 8000)]
    public void Unlimited_length_is_kept_only_when_allowed(bool keeps, int expected)
    {
        var limited = Character(TdsTypeCode.VarChar, 20);
        var unlimited = Character(TdsTypeCode.VarChar, TypeInfo.UnlimitedLength);

        var combined = UnionType.Combine(limited, unlimited, 0, 0, keeps);

        Assert.Equal(expected, combined.Type.Length);
    }
}

public sealed class OperatorDisplayNamesTests
{
    [Theory]
    [InlineData(1, "less than")]
    [InlineData(2, "equal to")]
    [InlineData(3, "less than or equal to")]
    [InlineData(4, "greater than")]
    [InlineData(5, "not equal to")]
    [InlineData(6, "greater than or equal to")]
    [InlineData(0x25, "is not")]
    [InlineData(0x42, "is")]
    [InlineData(0xc0, "binary is")]
    [InlineData(7, "Unknown operator")]
    public void Comparison_kinds_are_named(int kind, string expected) =>
        Assert.Equal(expected, OperatorDisplayNames.Of(ScalarClassNo.Comparison, kind));

    [Theory]
    [InlineData(0, "logical AND")]
    [InlineData(2, "logical OR")]
    [InlineData(5, "not")]
    [InlineData(1, "Unknown operator")]
    public void Logical_kinds_are_named(int kind, string expected) =>
        Assert.Equal(expected, OperatorDisplayNames.Of(ScalarClassNo.Logical, kind));

    [Fact]
    public void Constant_has_a_name() => Assert.Equal("constant", OperatorDisplayNames.Of(ScalarClassNo.Constant, 0));

    [Fact]
    public void Other_classes_are_unknown() => Assert.Equal("Unknown operator", OperatorDisplayNames.Of(ScalarClassNo.Case, 0));
}

public sealed class ConversionErrorReportTests
{
    private static readonly TypeInfo Int = TypeInfoConstruction.Init(TdsTypeCode.SqlInt);

    private static readonly TypeInfo Date = TypeInfoConstruction.Init(TdsTypeCode.Date);

    [Theory]
    [InlineData(ImplicitConversionCheck.IncompatibleTypes, 2, 2)]
    [InlineData(ImplicitConversionCheck.CollectionConversionRefused, 2, 2)]
    [InlineData(ImplicitConversionCheck.ExplicitConversionOnly, 3, 2)]
    [InlineData(ImplicitConversionCheck.ExplicitConversionOnlyForColumn, 3, 4)]
    [InlineData(ImplicitConversionCheck.UnresolvedCollation, 21, 0)]
    [InlineData(ImplicitConversionCheck.CollationNotSupportedForNonUnicode, 1, 0)]
    public void State_and_arguments_follow_the_number(int number, int state, int arguments)
    {
        var error = ConversionErrorReport.Create(number, Int, Date, "dbo.T", "number", 7);

        Assert.Equal(state, error.State);
        Assert.Equal(16, error.Severity);
        Assert.Equal(arguments, error.Arguments.Count);
        Assert.Equal(7u, error.Line);
    }

    [Fact]
    public void Unknown_number_has_no_state()
    {
        var error = ConversionErrorReport.Create(ImplicitConversionCheck.CodePageNotSupported, Int, Date, null, null, 0);

        Assert.Null(error.State);
        Assert.Null(error.Severity);
    }

    [Fact]
    public void Encrypted_type_is_not_named()
    {
        var encrypted = Int with { Flags = 0x10 };

        Assert.Empty(ConversionErrorReport.Create(ImplicitConversionCheck.IncompatibleTypes, encrypted, Date, null, null, 0).Arguments);
    }
}

public sealed class ConstantNegationTests
{
    private static BoundConstant Constant(byte xvt, int value, string? text) =>
        new(new object(), TypeInfoConstruction.Init(xvt), new RuleConstant(false, false, value, 0, text), 0);

    [Fact]
    public void Smallest_integer_becomes_a_numeric()
    {
        var constant = Constant(TdsTypeCode.SqlInt, int.MinValue, "-2147483648");

        constant.Negate();

        Assert.Equal(TdsTypeCode.Numeric, constant.Type.Xvt);
        Assert.Equal("2147483648", constant.Value.Text);
    }

    [Fact]
    public void Numeric_that_reaches_the_smallest_integer_becomes_an_integer()
    {
        var constant = Constant(TdsTypeCode.Numeric, 0, "2147483648");

        constant.Negate();

        Assert.Equal(TdsTypeCode.SqlInt, constant.Type.Xvt);
        Assert.Equal(int.MinValue, constant.Value.Value);
    }

    [Theory]
    [InlineData(TdsTypeCode.SqlInt, "5", "-5")]
    [InlineData(TdsTypeCode.SqlFloat, "-1.5", "1.5")]
    [InlineData(TdsTypeCode.Money, "3", "-3")]
    public void Sign_of_the_constant_is_changed(byte xvt, string text, string expected)
    {
        var constant = Constant(xvt, 5, text);

        constant.Negate();

        Assert.Equal(expected, constant.Value.Text);
        Assert.Equal(xvt, constant.Type.Xvt);
    }

    [Theory]
    [InlineData(TdsTypeCode.Money, "-9223372036854775808")]
    [InlineData(TdsTypeCode.VarChar, "a")]
    public void Constant_that_cannot_be_negated_is_refused(byte xvt, string text) =>
        Assert.Throws<NotSupportedException>(() => Constant(xvt, 0, text).Negate());
}
