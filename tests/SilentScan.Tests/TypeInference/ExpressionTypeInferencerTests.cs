using Microsoft.SqlServer.TransactSql.ScriptDom;
using SilentScan.Core.TypeInference;

namespace SilentScan.Tests.TypeInference;

public sealed class ExpressionTypeInferencerTests
{
    private static readonly SqlType IntType = new(SqlTypeCategory.Int);
    private static readonly SqlType DecimalType = new(SqlTypeCategory.Decimal, Precision: 9, Scale: 2);
    private static readonly SqlType VarCharType = new(SqlTypeCategory.VarChar, Length: 20, Collation: new Collation("SQL_Latin1_General_CP1_CI_AS"));
    private static readonly SqlType NVarCharType = new(SqlTypeCategory.NVarChar, Length: 20);

    private static ScalarExpression ParseExpression(string expressionSql)
    {
        var parser = new TSql160Parser(true);
        using var reader = new StringReader($"SELECT {expressionSql};");
        var fragment = parser.Parse(reader, out var errors);
        Assert.Empty(errors);

        var script = (TSqlScript)fragment;
        var select = (SelectStatement)script.Batches[0].Statements[0];
        var spec = (QuerySpecification)select.QueryExpression;
        return ((SelectScalarExpression)spec.SelectElements[0]).Expression;
    }

    private static SqlType? StubLeaf(ScalarExpression expression, IReadOnlyDictionary<string, SqlType?> typesByName) =>
        expression is ColumnReferenceExpression { MultiPartIdentifier.Identifiers: [.., { } last] }
            ? typesByName.GetValueOrDefault(last.Value)
            : null;

    private static SqlType? Resolve(string expressionSql, IReadOnlyDictionary<string, SqlType?> typesByName) =>
        ExpressionTypeInferencer.Resolve(ParseExpression(expressionSql), e => StubLeaf(e, typesByName), typeAliases: null);

    [Fact]
    public void Resolve_Arithmetic_CombinesByPrecedence()
    {
        var typesByName = new Dictionary<string, SqlType?> { ["IntCol"] = IntType, ["DecCol"] = DecimalType };

        var result = Resolve("IntCol * DecCol", typesByName);

        Assert.Equal(SqlTypeCategory.Decimal, result!.Category);
    }

    [Fact]
    public void Resolve_Parenthesis_UnwrapsToInnerType()
    {
        var typesByName = new Dictionary<string, SqlType?> { ["IntCol"] = IntType };

        Assert.Equal(SqlTypeCategory.Int, Resolve("(IntCol)", typesByName)!.Category);
    }

    [Fact]
    public void Resolve_Unary_UnwrapsToInnerType()
    {
        var typesByName = new Dictionary<string, SqlType?> { ["IntCol"] = IntType };

        Assert.Equal(SqlTypeCategory.Int, Resolve("-IntCol", typesByName)!.Category);
    }

    [Fact]
    public void Resolve_CastCall_ResolvesTargetType()
    {
        Assert.Equal(SqlTypeCategory.NVarChar, Resolve("CAST(1 AS NVARCHAR(10))", new Dictionary<string, SqlType?>())!.Category);
    }

    [Fact]
    public void Resolve_CastAndConvert_PropagateSourceCharacterCollationUnlessExplicitlyOverridden()
    {
        var typesByName = new Dictionary<string, SqlType?> { ["VarCharCol"] = VarCharType };

        var castResult = Resolve("CAST(VarCharCol AS VARCHAR(50))", typesByName);
        Assert.Equal("SQL_Latin1_General_CP1_CI_AS", castResult!.Collation?.Name);

        var convertResult = Resolve("CONVERT(NVARCHAR(50), VarCharCol)", typesByName);
        Assert.Equal("SQL_Latin1_General_CP1_CI_AS", convertResult!.Collation?.Name);

        var overridden = Resolve("CAST(VarCharCol AS VARCHAR(50)) COLLATE Latin1_General_100_CS_AS", typesByName);
        Assert.Equal("Latin1_General_100_CS_AS", overridden!.Collation?.Name);
        Assert.Equal(CollationSource.ExplicitCollateClause, overridden.Collation?.Source);
    }

    [Theory]
    [InlineData("XmlCol", SqlTypeCategory.Xml, "SqlVariantCol", SqlTypeCategory.SqlVariant, SqlTypeCategory.Xml)]
    [InlineData("XmlCol", SqlTypeCategory.Xml, "HierarchyCol", SqlTypeCategory.HierarchyId, SqlTypeCategory.Xml)]
    [InlineData("JsonCol", SqlTypeCategory.Json, "HierarchyCol", SqlTypeCategory.HierarchyId, SqlTypeCategory.Json)]
    [InlineData("HierarchyCol", SqlTypeCategory.HierarchyId, "SqlVariantCol", SqlTypeCategory.SqlVariant, SqlTypeCategory.HierarchyId)]
    public void Resolve_SearchedCase_UsesEnginePrecedenceForSpecialTypes(
        string leftName, SqlTypeCategory leftCategory, string rightName, SqlTypeCategory rightCategory, SqlTypeCategory expected)
    {
        var typesByName = new Dictionary<string, SqlType?>
        {
            ["Flag"] = new(SqlTypeCategory.Bit),
            [leftName] = new(leftCategory),
            [rightName] = new(rightCategory),
        };

        var result = Resolve($"CASE WHEN Flag = 1 THEN {leftName} ELSE {rightName} END", typesByName);

        Assert.Equal(expected, result!.Category);
    }

    [Fact]
    public void Resolve_SearchedCase_OracleVerified_MergesBranchesByPrecedence()
    {

        var typesByName = new Dictionary<string, SqlType?> { ["IntCol"] = IntType, ["DecCol"] = DecimalType };

        var result = Resolve("CASE WHEN 1 = 1 THEN IntCol ELSE DecCol END", typesByName);

        Assert.Equal(SqlTypeCategory.Decimal, result!.Category);
        Assert.Equal(12, result.Precision);
        Assert.Equal(2, result.Scale);
    }

    [Fact]
    public void Resolve_SimpleCase_OracleVerified_MergesBranchesByPrecedence()
    {
        var typesByName = new Dictionary<string, SqlType?> { ["IntCol"] = IntType, ["DecCol"] = DecimalType };

        var result = Resolve("CASE IntCol WHEN 1 THEN IntCol ELSE DecCol END", typesByName);

        Assert.Equal(SqlTypeCategory.Decimal, result!.Category);
        Assert.Equal(12, result.Precision);
        Assert.Equal(2, result.Scale);
    }

    [Fact]
    public void Resolve_SearchedCase_OracleVerified_MergeClampsPrecisionToThirtyEight_ScaleReducedByIntegralDigitsNotArithmeticPlusOneRule()
    {
        var typesByName = new Dictionary<string, SqlType?>
        {
            ["A"] = Decimal(9, 2),
            ["B"] = Decimal(37, 37),
        };

        var result = Resolve("CASE WHEN 1 = 1 THEN A ELSE B END", typesByName);

        Assert.Equal(SqlTypeCategory.Decimal, result!.Category);
        Assert.Equal(38, result.Precision);
        Assert.Equal(31, result.Scale);
    }

    [Fact]
    public void Resolve_Coalesce_OracleVerified_MergesAllBranchesByPrecedence()
    {
        var typesByName = new Dictionary<string, SqlType?> { ["VarcharCol"] = VarCharType, ["NVarcharCol"] = NVarCharType };

        var result = Resolve("COALESCE(VarcharCol, NVarcharCol)", typesByName);

        Assert.Equal(SqlTypeCategory.NVarChar, result!.Category);
    }

    [Fact]
    public void Resolve_Coalesce_OneUnresolvableBranch_NullsWholeResult()
    {

        var typesByName = new Dictionary<string, SqlType?> { ["IntCol"] = IntType };

        Assert.Null(Resolve("COALESCE(IntCol, UnknownCol)", typesByName));
    }

    [Fact]
    public void Resolve_IIf_OracleVerified_BehavesLikeCase()
    {
        var typesByName = new Dictionary<string, SqlType?> { ["IntCol"] = IntType, ["DecCol"] = DecimalType };

        var result = Resolve("IIF(1 = 1, IntCol, DecCol)", typesByName);

        Assert.Equal(SqlTypeCategory.Decimal, result!.Category);
    }

    [Fact]
    public void Resolve_NullIf_OracleVerified_AlwaysReturnsFirstExpressionType_NotPrecedenceMerge()
    {

        var typesByName = new Dictionary<string, SqlType?> { ["IntCol"] = IntType, ["DecCol"] = DecimalType };

        var result = Resolve("NULLIF(IntCol, DecCol)", typesByName);

        Assert.Equal(SqlTypeCategory.Int, result!.Category);
    }

    [Fact]
    public void Resolve_NullIf_ReversedOperandOrder_StillReturnsFirstExpressionType()
    {
        var typesByName = new Dictionary<string, SqlType?> { ["IntCol"] = IntType, ["DecCol"] = DecimalType };

        var result = Resolve("NULLIF(DecCol, IntCol)", typesByName);

        Assert.Equal(SqlTypeCategory.Decimal, result!.Category);
    }

    [Fact]
    public void Resolve_SearchedCase_OracleVerified_BareNullBranchIsIgnoredNotMergeed()
    {

        var typesByName = new Dictionary<string, SqlType?> { ["IntCol"] = IntType };

        var result = Resolve("CASE WHEN 1 = 1 THEN NULL ELSE IntCol END", typesByName);

        Assert.Equal(SqlTypeCategory.Int, result!.Category);
    }

    [Fact]
    public void Resolve_Coalesce_BareNullArgument_IsIgnoredNotMerged()
    {
        var typesByName = new Dictionary<string, SqlType?> { ["IntCol"] = IntType };

        var result = Resolve("COALESCE(NULL, IntCol)", typesByName);

        Assert.Equal(SqlTypeCategory.Int, result!.Category);
    }

    [Fact]
    public void Resolve_IIf_BareNullBranch_IsIgnoredNotMerged()
    {
        var typesByName = new Dictionary<string, SqlType?> { ["IntCol"] = IntType };

        var result = Resolve("IIF(1 = 1, NULL, IntCol)", typesByName);

        Assert.Equal(SqlTypeCategory.Int, result!.Category);
    }

    [Fact]
    public void Resolve_Coalesce_OneUnresolvableNonNullBranch_StillNullsWholeResult()
    {

        var typesByName = new Dictionary<string, SqlType?> { ["IntCol"] = IntType };

        Assert.Null(Resolve("COALESCE(NULL, IntCol, UnknownCol)", typesByName));
    }

    [Fact]
    public void Resolve_SearchedCase_OracleVerified_SameCategoryDifferingLength_WidensToTheLonger()
    {

        var typesByName = new Dictionary<string, SqlType?>
        {
            ["Nvarchar10Col"] = new SqlType(SqlTypeCategory.NVarChar, Length: 10),
            ["Nvarchar20Col"] = new SqlType(SqlTypeCategory.NVarChar, Length: 20),
        };

        var result = Resolve("CASE WHEN 1 = 1 THEN Nvarchar10Col ELSE Nvarchar20Col END", typesByName);

        Assert.Equal(SqlTypeCategory.NVarChar, result!.Category);
        Assert.Equal(20, result.Length);
    }

    [Fact]
    public void Resolve_SearchedCase_OracleVerified_SameCategoryDifferingLengthReversedOrder_StillWidensToTheLonger()
    {
        var typesByName = new Dictionary<string, SqlType?>
        {
            ["Nvarchar10Col"] = new SqlType(SqlTypeCategory.NVarChar, Length: 10),
            ["Nvarchar20Col"] = new SqlType(SqlTypeCategory.NVarChar, Length: 20),
        };

        var result = Resolve("CASE WHEN 1 = 1 THEN Nvarchar20Col ELSE Nvarchar10Col END", typesByName);

        Assert.Equal(20, result!.Length);
    }

    [Fact]
    public void Resolve_SearchedCase_OracleVerified_OneBranchIsMax_ResultIsMaxRegardlessOfPosition()
    {

        var typesByName = new Dictionary<string, SqlType?>
        {
            ["Nvarchar10Col"] = new SqlType(SqlTypeCategory.NVarChar, Length: 10),
            ["NvarcharMaxCol"] = new SqlType(SqlTypeCategory.NVarChar, IsMax: true),
        };

        var thenIsMax = Resolve("CASE WHEN 1 = 1 THEN NvarcharMaxCol ELSE Nvarchar10Col END", typesByName);
        var elseIsMax = Resolve("CASE WHEN 1 = 1 THEN Nvarchar10Col ELSE NvarcharMaxCol END", typesByName);

        Assert.True(thenIsMax!.IsMax);
        Assert.True(elseIsMax!.IsMax);
    }

    [Fact]
    public void Resolve_SearchedCase_OracleVerified_SameCategorySameLength_PreservesTheLength()
    {

        var typesByName = new Dictionary<string, SqlType?>
        {
            ["A"] = new SqlType(SqlTypeCategory.VarChar, Length: 20, Collation: new Collation("SQL_Latin1_General_CP1_CI_AS")),
            ["B"] = new SqlType(SqlTypeCategory.VarChar, Length: 20, Collation: new Collation("SQL_Latin1_General_CP1_CI_AS")),
        };

        var result = Resolve("CASE WHEN 1 = 1 THEN A ELSE B END", typesByName);

        Assert.Equal(20, result!.Length);
    }

    [Fact]
    public void Resolve_StringConcatenation_OracleVerified_SumsLengthsRatherThanMax()
    {

        var typesByName = new Dictionary<string, SqlType?>
        {
            ["A"] = new SqlType(SqlTypeCategory.VarChar, Length: 10, Collation: new Collation("SQL_Latin1_General_CP1_CI_AS")),
            ["B"] = new SqlType(SqlTypeCategory.VarChar, Length: 15, Collation: new Collation("SQL_Latin1_General_CP1_CI_AS")),
        };

        var result = Resolve("A + B", typesByName);

        Assert.Equal(SqlTypeCategory.VarChar, result!.Category);
        Assert.Equal(25, result.Length);
    }

    [Fact]
    public void Resolve_StringConcatenation_OracleVerified_CapsAtHardMaximumRatherThanPromotingToMax()
    {

        var typesByName = new Dictionary<string, SqlType?>
        {
            ["A"] = new SqlType(SqlTypeCategory.VarChar, Length: 5000),
            ["B"] = new SqlType(SqlTypeCategory.VarChar, Length: 5000),
        };

        var result = Resolve("A + B", typesByName);

        Assert.False(result!.IsMax);
        Assert.Equal(8000, result.Length);
    }

    [Fact]
    public void Resolve_StringConcatenation_NvarcharCapsAtFourThousandCharacters()
    {
        var typesByName = new Dictionary<string, SqlType?>
        {
            ["A"] = new SqlType(SqlTypeCategory.NVarChar, Length: 3000),
            ["B"] = new SqlType(SqlTypeCategory.NVarChar, Length: 3000),
        };

        var result = Resolve("A + B", typesByName);

        Assert.False(result!.IsMax);
        Assert.Equal(4000, result.Length);
    }

    [Theory]
    [InlineData("CASE WHEN A IS NULL THEN A ELSE B END")]
    [InlineData("COALESCE(A, B)")]
    [InlineData("IIF(A IS NULL, A, B)")]
    [InlineData("CHOOSE(1, A, B)")]
    public void Resolve_BranchMergeIntoUnicode_CapsAtFourThousandCharacters(string expression)
    {
        var typesByName = new Dictionary<string, SqlType?>
        {
            ["A"] = new SqlType(SqlTypeCategory.VarChar, Length: 8000),
            ["B"] = new SqlType(SqlTypeCategory.NVarChar, Length: 10),
        };

        var result = Resolve(expression, typesByName);

        Assert.Equal(SqlTypeCategory.NVarChar, result!.Category);
        Assert.Equal(4000, result.Length);
    }

    [Fact]
    public void Resolve_BranchMergeOfWideBinaryIntoUnicode_CapsAtFourThousandCharacters()
    {
        var typesByName = new Dictionary<string, SqlType?>
        {
            ["A"] = new SqlType(SqlTypeCategory.VarBinary, Length: 8000),
            ["B"] = new SqlType(SqlTypeCategory.NVarChar, Length: 10),
        };

        Assert.Equal(4000, Resolve("COALESCE(A, B)", typesByName)!.Length);
    }

    [Fact]
    public void Resolve_BinaryConcatenation_CapsAtEightThousandBytesRatherThanPromotingToMax()
    {
        var typesByName = new Dictionary<string, SqlType?>
        {
            ["A"] = new SqlType(SqlTypeCategory.VarBinary, Length: 8000),
            ["B"] = new SqlType(SqlTypeCategory.Binary, Length: 1),
        };

        var result = Resolve("A + B", typesByName);

        Assert.False(result!.IsMax);
        Assert.Equal(SqlTypeCategory.VarBinary, result.Category);
        Assert.Equal(8000, result.Length);
    }

    [Theory]
    [InlineData("A + B", 41)]
    [InlineData("B + A", 41)]
    [InlineData("A + A", 80)]
    public void Resolve_RowVersionConcatenation_CountsFortyBytesPerRowVersionOperand(string expression, int length)
    {
        var typesByName = new Dictionary<string, SqlType?>
        {
            ["A"] = new SqlType(SqlTypeCategory.Timestamp),
            ["B"] = new SqlType(SqlTypeCategory.Binary, Length: 1),
        };

        var result = Resolve(expression, typesByName);

        Assert.Equal(SqlTypeCategory.VarBinary, result!.Category);
        Assert.Equal(length, result.Length);
    }

    [Fact]
    public void Resolve_StringConcatenation_EitherSideMax_ResultIsMax()
    {

        var typesByName = new Dictionary<string, SqlType?>
        {
            ["A"] = new SqlType(SqlTypeCategory.VarChar, IsMax: true),
            ["B"] = new SqlType(SqlTypeCategory.VarChar, Length: 10),
        };

        Assert.True(Resolve("A + B", typesByName)!.IsMax);
    }

    [Fact]
    public void Resolve_SearchedCase_OracleVerified_SameCoercibilityDifferingCollationNames_NullsWholeResult()
    {

        var typesByName = new Dictionary<string, SqlType?>
        {
            ["A"] = new SqlType(SqlTypeCategory.VarChar, Length: 10, Collation: new Collation("SQL_Latin1_General_CP1_CI_AS", CollationSource.ColumnExplicit)),
            ["B"] = new SqlType(SqlTypeCategory.VarChar, Length: 10, Collation: new Collation("Latin1_General_BIN", CollationSource.ColumnExplicit)),
        };

        var result = Resolve("CASE WHEN 1 = 1 THEN A ELSE B END", typesByName);

        Assert.Null(result);
    }

    [Fact]
    public void Resolve_SearchedCase_OracleVerified_ColumnExplicitAndDatabaseDefaultCollation_AreTheSameCoercibilityTier_NullsWholeResult()
    {

        var typesByName = new Dictionary<string, SqlType?>
        {
            ["A"] = new SqlType(SqlTypeCategory.VarChar, Length: 10, Collation: new Collation("SQL_Latin1_General_CP1_CI_AS", CollationSource.ColumnExplicit)),
            ["B"] = new SqlType(SqlTypeCategory.VarChar, Length: 10, Collation: new Collation("Latin1_General_CI_AS", CollationSource.DatabaseDefaultFromDdl)),
        };

        var result = Resolve("CASE WHEN 1 = 1 THEN A ELSE B END", typesByName);

        Assert.Null(result);
    }

    [Fact]
    public void Resolve_SearchedCase_OracleVerified_ExplicitCollateBranchOutranksColumnCollation_NoAmbiguity()
    {

        var typesByName = new Dictionary<string, SqlType?>
        {
            ["A"] = new SqlType(SqlTypeCategory.VarChar, Length: 10, Collation: new Collation("Latin1_General_BIN", CollationSource.ExplicitCollateClause)),
            ["B"] = new SqlType(SqlTypeCategory.VarChar, Length: 10, Collation: new Collation("SQL_Latin1_General_CP1_CI_AS", CollationSource.ColumnExplicit)),
        };

        var result = Resolve("CASE WHEN 1 = 1 THEN A ELSE B END", typesByName);

        Assert.NotNull(result);
        Assert.Equal("Latin1_General_BIN", result!.Collation!.Name);
    }

    [Fact]
    public void Resolve_SearchedCase_OracleVerified_ExplicitCollateBranchWinsRegardlessOfPosition()
    {

        var typesByName = new Dictionary<string, SqlType?>
        {
            ["A"] = new SqlType(SqlTypeCategory.VarChar, Length: 10, Collation: new Collation("SQL_Latin1_General_CP1_CI_AS", CollationSource.ColumnExplicit)),
            ["B"] = new SqlType(SqlTypeCategory.VarChar, Length: 10, Collation: new Collation("Latin1_General_BIN", CollationSource.ExplicitCollateClause)),
        };

        var result = Resolve("CASE WHEN 1 = 1 THEN A ELSE B END", typesByName);

        Assert.NotNull(result);
        Assert.Equal("Latin1_General_BIN", result!.Collation!.Name);
    }

    [Fact]
    public void Resolve_SearchedCase_OracleVerified_CrossCategoryStringMerge_LengthIsMaxOfBranchLengths()
    {

        var typesByName = new Dictionary<string, SqlType?>
        {
            ["NvarcharCol"] = new SqlType(SqlTypeCategory.NVarChar, Length: 20),
            ["CharCol"] = new SqlType(SqlTypeCategory.Char, Length: 10),
        };

        var result = Resolve("CASE WHEN 1 = 1 THEN NvarcharCol ELSE CharCol END", typesByName);

        Assert.Equal(SqlTypeCategory.NVarChar, result!.Category);
        Assert.Equal(20, result.Length);
        Assert.True(result.LengthKnown);
    }

    [Fact]
    public void Resolve_SearchedCase_OracleVerified_CrossCategoryStringMerge_LengthIsMaxEvenWhenFixedLengthBranchIsLonger()
    {

        var typesByName = new Dictionary<string, SqlType?>
        {
            ["CharCol"] = new SqlType(SqlTypeCategory.Char, Length: 20),
            ["VarcharCol"] = new SqlType(SqlTypeCategory.VarChar, Length: 5),
        };

        var result = Resolve("CASE WHEN 1 = 1 THEN CharCol ELSE VarcharCol END", typesByName);

        Assert.Equal(SqlTypeCategory.VarChar, result!.Category);
        Assert.Equal(20, result.Length);
        Assert.True(result.LengthKnown);
    }

    [Fact]
    public void Resolve_SearchedCase_OracleVerified_VarbinaryVersusChar_WinningCategoryPromotedToVariableLength()
    {
        var typesByName = new Dictionary<string, SqlType?>
        {
            ["VarbinaryCol"] = new SqlType(SqlTypeCategory.VarBinary, Length: 5),
            ["CharCol"] = new SqlType(SqlTypeCategory.Char, Length: 3),
        };

        var result = Resolve("CASE WHEN 1 = 1 THEN VarbinaryCol ELSE CharCol END", typesByName);

        Assert.Equal(SqlTypeCategory.VarChar, result!.Category);
    }

    [Fact]
    public void Resolve_SearchedCase_OracleVerified_VarbinaryVersusNChar_WinningCategoryPromotedToVariableLength()
    {
        var typesByName = new Dictionary<string, SqlType?>
        {
            ["VarbinaryCol"] = new SqlType(SqlTypeCategory.VarBinary, Length: 5),
            ["NCharCol"] = new SqlType(SqlTypeCategory.NChar, Length: 2),
        };

        var result = Resolve("CASE WHEN 1 = 1 THEN VarbinaryCol ELSE NCharCol END", typesByName);

        Assert.Equal(SqlTypeCategory.NVarChar, result!.Category);
    }

    [Fact]
    public void Resolve_SearchedCase_OracleVerified_VarcharVersusNChar_WinningCategoryPromotedToVariableLength()
    {
        var typesByName = new Dictionary<string, SqlType?>
        {
            ["VarcharCol2"] = new SqlType(SqlTypeCategory.VarChar, Length: 4),
            ["NCharCol"] = new SqlType(SqlTypeCategory.NChar, Length: 2),
        };

        var result = Resolve("CASE WHEN 1 = 1 THEN VarcharCol2 ELSE NCharCol END", typesByName);

        Assert.Equal(SqlTypeCategory.NVarChar, result!.Category);
    }

    [Fact]
    public void Resolve_SearchedCase_OracleVerified_BinaryVersusChar_BothFixedLength_NoPromotionNeeded()
    {
        var typesByName = new Dictionary<string, SqlType?>
        {
            ["BinaryCol"] = new SqlType(SqlTypeCategory.Binary, Length: 2),
            ["CharCol"] = new SqlType(SqlTypeCategory.Char, Length: 3),
        };

        var result = Resolve("CASE WHEN 1 = 1 THEN BinaryCol ELSE CharCol END", typesByName);

        Assert.Equal(SqlTypeCategory.Char, result!.Category);
    }

    private static SqlType Decimal(int precision, int scale) => new(SqlTypeCategory.Decimal, Precision: precision, Scale: scale);

    [Theory]
    [InlineData("A + B", 6, 2)]
    [InlineData("A - B", 6, 2)]
    [InlineData("A * B", 11, 4)]
    [InlineData("A / B", 13, 8)]
    public void Resolve_Arithmetic_OracleVerified_DecimalWithDecimal_ExactPrecisionAndScale(string expressionSql, int expectedPrecision, int expectedScale)
    {
        var typesByName = new Dictionary<string, SqlType?> { ["A"] = Decimal(5, 2), ["B"] = Decimal(5, 2) };

        var result = Resolve(expressionSql, typesByName);

        Assert.Equal(SqlTypeCategory.Decimal, result!.Category);
        Assert.Equal(expectedPrecision, result.Precision);
        Assert.Equal(expectedScale, result.Scale);
    }

    [Fact]
    public void Resolve_Arithmetic_OracleVerified_IntPlusDecimal_NormalizesIntToDecimalTenZero()
    {
        var typesByName = new Dictionary<string, SqlType?> { ["A"] = IntType, ["B"] = Decimal(5, 2) };

        var result = Resolve("A + B", typesByName);

        Assert.Equal(13, result!.Precision);
        Assert.Equal(2, result.Scale);
    }

    [Fact]
    public void Resolve_Arithmetic_OracleVerified_DecimalPlusInt_SameResultRegardlessOfOperandOrder()
    {
        var typesByName = new Dictionary<string, SqlType?> { ["A"] = Decimal(5, 2), ["B"] = IntType };

        var result = Resolve("A + B", typesByName);

        Assert.Equal(13, result!.Precision);
        Assert.Equal(2, result.Scale);
    }

    [Fact]
    public void Resolve_Arithmetic_OracleVerified_BigIntPlusDecimal_NormalizesBigIntToDecimalNineteenZero()
    {
        var typesByName = new Dictionary<string, SqlType?> { ["A"] = new SqlType(SqlTypeCategory.BigInt), ["B"] = Decimal(5, 2) };

        var result = Resolve("A + B", typesByName);

        Assert.Equal(22, result!.Precision);
        Assert.Equal(2, result.Scale);
    }

    [Fact]
    public void Resolve_Arithmetic_OracleVerified_TinyIntPlusDecimal_NormalizesTinyIntToDecimalThreeZero()
    {
        var typesByName = new Dictionary<string, SqlType?> { ["A"] = new SqlType(SqlTypeCategory.TinyInt), ["B"] = Decimal(5, 2) };

        var result = Resolve("A + B", typesByName);

        Assert.Equal(6, result!.Precision);
        Assert.Equal(2, result.Scale);
    }

    [Fact]
    public void Resolve_Arithmetic_OracleVerified_SmallIntPlusDecimal_NormalizesSmallIntToDecimalFiveZero()
    {
        var typesByName = new Dictionary<string, SqlType?> { ["A"] = new SqlType(SqlTypeCategory.SmallInt), ["B"] = Decimal(5, 2) };

        var result = Resolve("A + B", typesByName);

        Assert.Equal(8, result!.Precision);
        Assert.Equal(2, result.Scale);
    }

    [Fact]
    public void Resolve_Arithmetic_OracleVerified_MultiplyMixedPrecisionScale()
    {
        var typesByName = new Dictionary<string, SqlType?> { ["A"] = Decimal(9, 2), ["B"] = Decimal(9, 4) };

        var result = Resolve("A * B", typesByName);

        Assert.Equal(19, result!.Precision);
        Assert.Equal(6, result.Scale);
    }

    [Fact]
    public void Resolve_Arithmetic_OracleVerified_DivideMixedPrecisionScale()
    {
        var typesByName = new Dictionary<string, SqlType?> { ["A"] = Decimal(9, 2), ["B"] = Decimal(5, 4) };

        var result = Resolve("A / B", typesByName);

        Assert.Equal(19, result!.Precision);
        Assert.Equal(8, result.Scale);
    }

    [Fact]
    public void Resolve_Arithmetic_OracleVerified_ModuloMixedPrecisionScale()
    {
        var typesByName = new Dictionary<string, SqlType?> { ["A"] = Decimal(9, 2), ["B"] = Decimal(5, 4) };

        var result = Resolve("A % B", typesByName);

        Assert.Equal(5, result!.Precision);
        Assert.Equal(4, result.Scale);
    }

    [Fact]
    public void Resolve_Arithmetic_OracleVerified_ModuloNeverFallsBackToLeftOperandVerbatim()
    {
        var typesByName = new Dictionary<string, SqlType?> { ["A"] = Decimal(10, 3), ["B"] = Decimal(6, 2) };

        var result = Resolve("A % B", typesByName);

        Assert.Equal(7, result!.Precision);
        Assert.Equal(3, result.Scale);
    }

    [Fact]
    public void Resolve_Arithmetic_OracleVerified_AddExactlyAtPrecisionThirtyEight_NoCappingNeeded()
    {
        var typesByName = new Dictionary<string, SqlType?> { ["A"] = Decimal(38, 0), ["B"] = Decimal(38, 0) };

        var result = Resolve("A + B", typesByName);

        Assert.Equal(38, result!.Precision);
        Assert.Equal(0, result.Scale);
    }

    [Fact]
    public void Resolve_Arithmetic_OracleVerified_AddOverflowsThirtyEight_ScaleUnchangedIntegralPartTruncated()
    {
        var typesByName = new Dictionary<string, SqlType?> { ["A"] = Decimal(38, 37), ["B"] = Decimal(38, 37) };

        var result = Resolve("A + B", typesByName);

        Assert.Equal(38, result!.Precision);
        Assert.Equal(37, result.Scale);
    }

    [Fact]
    public void Resolve_Arithmetic_OracleVerified_AddOverflowsThirtyEight_ScaleCanReduceBelowMultiplyDivideFloor()
    {
        var typesByName = new Dictionary<string, SqlType?> { ["A"] = Decimal(38, 0), ["B"] = Decimal(38, 38) };

        var result = Resolve("A + B", typesByName);

        Assert.Equal(38, result!.Precision);
        Assert.Equal(0, result.Scale);
    }

    [Fact]
    public void Resolve_Arithmetic_OracleVerified_MultiplyOverflowsThirtyEight_ScaleFloorsAtSix()
    {
        var typesByName = new Dictionary<string, SqlType?> { ["A"] = Decimal(38, 10), ["B"] = Decimal(38, 0) };

        var result = Resolve("A * B", typesByName);

        Assert.Equal(38, result!.Precision);
        Assert.Equal(6, result.Scale);
    }

    [Fact]
    public void Resolve_Arithmetic_OracleVerified_MultiplyOverflow_PreservesIntegralDigitsWhenUnderThirtyTwo()
    {
        var typesByName = new Dictionary<string, SqlType?> { ["A"] = Decimal(20, 10), ["B"] = Decimal(20, 10) };

        var result = Resolve("A * B", typesByName);

        Assert.Equal(38, result!.Precision);
        Assert.Equal(17, result.Scale);
    }

    [Fact]
    public void Resolve_Arithmetic_OracleVerified_DivideOverflowsThirtyEight_ScaleFloorsAtSix()
    {
        var typesByName = new Dictionary<string, SqlType?> { ["A"] = Decimal(38, 0), ["B"] = Decimal(38, 38) };

        var result = Resolve("A / B", typesByName);

        Assert.Equal(38, result!.Precision);
        Assert.Equal(6, result.Scale);
    }

    [Fact]
    public void Resolve_Arithmetic_OracleVerified_MoneyPlusDecimal_NormalizesMoneyToDecimalNineteenFour()
    {
        var typesByName = new Dictionary<string, SqlType?> { ["A"] = new SqlType(SqlTypeCategory.Money), ["B"] = Decimal(5, 2) };

        var result = Resolve("A + B", typesByName);

        Assert.Equal(SqlTypeCategory.Decimal, result!.Category);
        Assert.Equal(20, result.Precision);
        Assert.Equal(4, result.Scale);
    }

    [Fact]
    public void Resolve_Arithmetic_OracleVerified_MoneyPlusMoney_NoDecimalOperand_StaysMoney()
    {
        var typesByName = new Dictionary<string, SqlType?> { ["A"] = new SqlType(SqlTypeCategory.Money), ["B"] = new SqlType(SqlTypeCategory.Money) };

        var result = Resolve("A + B", typesByName);

        Assert.Equal(SqlTypeCategory.Money, result!.Category);
    }

    [Fact]
    public void Resolve_Arithmetic_FloatOperand_UnresolvedByExactFormula_FallsBackToPrecedenceOnly()
    {
        var typesByName = new Dictionary<string, SqlType?> { ["A"] = new SqlType(SqlTypeCategory.Float), ["B"] = Decimal(5, 2) };

        var result = Resolve("A + B", typesByName);

        Assert.Equal(SqlTypeCategory.Float, result!.Category);
    }

    [Fact]
    public void Resolve_Arithmetic_PureIntegerFamily_NeverPromotedToDecimal()
    {
        var typesByName = new Dictionary<string, SqlType?> { ["A"] = IntType, ["B"] = new SqlType(SqlTypeCategory.BigInt) };

        var result = Resolve("A + B", typesByName);

        Assert.Equal(SqlTypeCategory.BigInt, result!.Category);
        Assert.Null(result.Precision);
    }

    [Fact]
    public void Resolve_Arithmetic_DecimalOperandMissingScale_DeclinesExactFormula_FallsBackToPrecedenceOnly()
    {
        var typesByName = new Dictionary<string, SqlType?>
        {
            ["A"] = new SqlType(SqlTypeCategory.Decimal, Precision: 9),
            ["B"] = Decimal(5, 2),
        };

        var result = Resolve("A + B", typesByName);

        Assert.Equal(SqlTypeCategory.Decimal, result!.Category);
        Assert.Equal(9, result.Precision);
        Assert.Null(result.Scale);
    }

    [Fact]
    public void Resolve_FunctionCall_FixedReturnTypeBuiltin_ResolvesToBuiltinRegistryType()
    {
        var result = Resolve("GETDATE()", new Dictionary<string, SqlType?>());

        Assert.Equal(SqlTypeCategory.DateTime, result!.Category);
    }

    [Fact]
    public void Resolve_FunctionCall_ArgumentTypeBuiltin_ResolvesArgumentExpressionRecursively()
    {
        var typesByName = new Dictionary<string, SqlType?> { ["IntCol"] = IntType, ["DecCol"] = DecimalType };

        var result = Resolve("ISNULL(IntCol * DecCol, 0)", typesByName);

        Assert.Equal(SqlTypeCategory.Decimal, result!.Category);
    }

    [Fact]
    public void Resolve_FunctionCall_LengthVaryingBuiltin_TakesTheLiteralLengthCappedByTheArgument()
    {
        var typesByName = new Dictionary<string, SqlType?> { ["A"] = VarCharType };

        Assert.Equal(5, Resolve("SUBSTRING(A, 1, 5)", typesByName)!.Length);
        Assert.Equal(20, Resolve("SUBSTRING(A, 1, 50)", typesByName)!.Length);
        Assert.Equal(20, Resolve("SUBSTRING(A, 1, B)", new Dictionary<string, SqlType?> { ["A"] = VarCharType, ["B"] = new SqlType(SqlTypeCategory.Int) })!.Length);
        Assert.Equal(1, Resolve("SUBSTRING(A, 1, 0)", typesByName)!.Length);
    }

    [Fact]
    public void Resolve_FunctionCall_UnknownFunction_ResolvesToNullRatherThanGuessing()
    {
        var result = Resolve("dbo.SomeScalarFunction(1)", new Dictionary<string, SqlType?>());

        Assert.Null(result);
    }

    [Fact]
    public void Resolve_LeftFunctionCall_ParsesToItsOwnScriptDomNodeType_StillResolvesArgumentType()
    {
        var typesByName = new Dictionary<string, SqlType?> { ["A"] = VarCharType };

        var result = Resolve("LEFT(A, 5)", typesByName);

        Assert.Equal(SqlTypeCategory.VarChar, result!.Category);
        Assert.Equal(5, result.Length);
    }

    [Fact]
    public void Resolve_RightFunctionCall_ParsesToItsOwnScriptDomNodeType_StillResolvesArgumentType()
    {
        var typesByName = new Dictionary<string, SqlType?> { ["A"] = VarCharType };

        var result = Resolve("RIGHT(A, 5)", typesByName);

        Assert.Equal(SqlTypeCategory.VarChar, result!.Category);
        Assert.Equal(5, result.Length);
    }

    [Fact]
    public void Resolve_ExplicitCollateOnColumnReference_OverridesTheColumnsOwnCollation()
    {
        var typesByName = new Dictionary<string, SqlType?> { ["A"] = VarCharType };

        var result = Resolve("A COLLATE Latin1_General_BIN", typesByName);

        Assert.Equal(SqlTypeCategory.VarChar, result!.Category);
        Assert.Equal("Latin1_General_BIN", result.Collation!.Name);
    }

    [Fact]
    public void Resolve_WithoutExplicitCollate_ColumnKeepsItsOwnCollation()
    {
        var typesByName = new Dictionary<string, SqlType?> { ["A"] = VarCharType };

        var result = Resolve("A", typesByName);

        Assert.Equal(VarCharType.Collation!.Name, result!.Collation!.Name);
    }

    [Fact]
    public void Resolve_ExplicitCollateOnColumnReference_OutranksTheOtherSidesColumnCollation_InAComparisonMerge()
    {
        var typesByName = new Dictionary<string, SqlType?>
        {
            ["A"] = new SqlType(SqlTypeCategory.VarChar, Length: 10, Collation: new Collation("SQL_Latin1_General_CP1_CI_AS", CollationSource.ColumnExplicit)),
            ["B"] = new SqlType(SqlTypeCategory.VarChar, Length: 10, Collation: new Collation("SQL_Latin1_General_CP1_CI_AS", CollationSource.ColumnExplicit)),
        };

        var result = Resolve("CASE WHEN 1 = 1 THEN A COLLATE Latin1_General_BIN ELSE B END", typesByName);

        Assert.NotNull(result);
        Assert.Equal("Latin1_General_BIN", result!.Collation!.Name);
    }

    [Theory]
    [InlineData(30, 4)]
    [InlineData(5, 2)]
    [InlineData(2, 0)]
    public void Resolve_Sum_OracleVerified_AlwaysWidensPrecisionToThirtyEightPreservingScale(int precision, int scale)
    {
        var typesByName = new Dictionary<string, SqlType?> { ["A"] = Decimal(precision, scale) };

        var result = Resolve("SUM(A)", typesByName);

        Assert.Equal(SqlTypeCategory.Decimal, result!.Category);
        Assert.Equal(38, result.Precision);
        Assert.Equal(scale, result.Scale);
    }

    [Theory]
    [InlineData(5, 2, 6)]
    [InlineData(2, 0, 6)]
    [InlineData(30, 4, 6)]
    [InlineData(20, 10, 10)]
    [InlineData(15, 9, 9)]
    public void Resolve_Avg_OracleVerified_WidensPrecisionToThirtyEightAndScaleToAtLeastSix(int precision, int scale, int expectedScale)
    {
        var typesByName = new Dictionary<string, SqlType?> { ["A"] = Decimal(precision, scale) };

        var result = Resolve("AVG(A)", typesByName);

        Assert.Equal(SqlTypeCategory.Decimal, result!.Category);
        Assert.Equal(38, result.Precision);
        Assert.Equal(expectedScale, result.Scale);
    }

    [Fact]
    public void Resolve_Min_OracleVerified_DoesNotWidenDecimalPrecisionUnlikeSumAndAvg()
    {
        var typesByName = new Dictionary<string, SqlType?> { ["A"] = Decimal(5, 2) };

        var result = Resolve("MIN(A)", typesByName);

        Assert.Equal(5, result!.Precision);
        Assert.Equal(2, result.Scale);
    }

    [Theory]
    [InlineData("SUM")]
    [InlineData("AVG")]
    public void Resolve_SumAndAvg_OracleVerified_WidenRealArgumentToFloat(string aggregate)
    {
        var typesByName = new Dictionary<string, SqlType?> { ["A"] = new SqlType(SqlTypeCategory.Real) };

        var result = Resolve($"{aggregate}(A)", typesByName);

        Assert.Equal(SqlTypeCategory.Float, result!.Category);
    }

    [Fact]
    public void Resolve_Arithmetic_OracleVerified_IntPlusMoney_CategoryPrecedenceWinnerIsMoney()
    {
        var typesByName = new Dictionary<string, SqlType?> { ["A"] = IntType, ["B"] = new SqlType(SqlTypeCategory.Money) };

        var result = Resolve("A + B", typesByName);

        Assert.Equal(SqlTypeCategory.Money, result!.Category);
    }

    [Fact]
    public void Resolve_Arithmetic_OracleVerified_BitPlusTinyInt_CategoryPrecedenceWinnerIsTinyInt()
    {
        var typesByName = new Dictionary<string, SqlType?> { ["A"] = new SqlType(SqlTypeCategory.Bit), ["B"] = new SqlType(SqlTypeCategory.TinyInt) };

        var result = Resolve("A + B", typesByName);

        Assert.Equal(SqlTypeCategory.TinyInt, result!.Category);
    }

    [Theory]
    [InlineData("ABS", 5, 5, 6, 5)]
    [InlineData("ABS", 38, 38, 38, 37)]
    [InlineData("ABS", 10, 4, 10, 4)]
    [InlineData("RADIANS", 38, 25, 38, 25)]
    [InlineData("DEGREES", 38, 25, 38, 25)]
    [InlineData("RADIANS", 10, 2, 38, 18)]
    public void Resolve_ArgumentShapedNumeric_PreservesEnginePrecisionAndScale(string functionName, int precision, int scale, int expectedPrecision, int expectedScale)
    {
        var typesByName = new Dictionary<string, SqlType?> { ["A"] = new SqlType(SqlTypeCategory.Decimal, Precision: precision, Scale: scale) };

        var result = Resolve($"{functionName}(A)", typesByName);

        Assert.Equal(SqlTypeCategory.Decimal, result!.Category);
        Assert.Equal(expectedPrecision, result.Precision);
        Assert.Equal(expectedScale, result.Scale);
    }

    [Fact]
    public void Resolve_StringAgg_MaxSeparatorDoesNotPromoteResultToMax()
    {
        var typesByName = new Dictionary<string, SqlType?>
        {
            ["A"] = new SqlType(SqlTypeCategory.VarChar, Length: 10),
            ["Sep"] = new SqlType(SqlTypeCategory.VarChar, IsMax: true),
        };

        var result = Resolve("STRING_AGG(A, Sep)", typesByName);

        Assert.Equal(SqlTypeCategory.VarChar, result!.Category);
        Assert.False(result.IsMax);
    }

    [Theory]
    [InlineData(SqlTypeCategory.Text, "SUBSTRING(A, 1, 10)", SqlTypeCategory.VarChar, 10)]
    [InlineData(SqlTypeCategory.Text, "SUBSTRING(A, 1, N)", SqlTypeCategory.VarChar, 8000)]
    [InlineData(SqlTypeCategory.NText, "SUBSTRING(A, 1, N)", SqlTypeCategory.NVarChar, 4000)]
    public void Resolve_SubstringOnLegacyLob_ClampsToEngineVarCharCap(SqlTypeCategory inputCategory, string expr, SqlTypeCategory expectedCategory, int expectedLength)
    {
        var typesByName = new Dictionary<string, SqlType?>
        {
            ["A"] = new SqlType(inputCategory),
            ["N"] = new SqlType(SqlTypeCategory.Int),
        };

        var result = Resolve(expr, typesByName);

        Assert.Equal(expectedCategory, result!.Category);
        Assert.Equal(expectedLength, result.Length);
        Assert.True(result.LengthKnown);
    }

    [Theory]
    [InlineData(SqlTypeCategory.NVarChar, 100, "Latin1_General_100_CI_AS_SC", "LEFT(A, 5)", 10)]
    [InlineData(SqlTypeCategory.NVarChar, 100, "Japanese_Bushu_Kakusu_140_CI_AI_VSS", "LEFT(A, 5)", 20)]
    [InlineData(SqlTypeCategory.NVarChar, 100, "Japanese_XJIS_140_CI_AS", "LEFT(A, 5)", 20)]
    [InlineData(SqlTypeCategory.NVarChar, 100, "Japanese_XJIS_140_BIN2", "LEFT(A, 5)", 5)]
    [InlineData(SqlTypeCategory.NVarChar, 100, "Chinese_Simplified_Pinyin_160_CI_AS_SC_UTF8", "LEFT(A, 5)", 10)]
    [InlineData(SqlTypeCategory.VarChar, 100, "Latin1_General_100_CI_AS_SC_UTF8", "RIGHT(A, 5)", 40)]
    [InlineData(SqlTypeCategory.VarChar, 100, "Japanese_CI_AS", "SUBSTRING(A, 1, 5)", 10)]
    [InlineData(SqlTypeCategory.VarChar, 100, "SQL_Latin1_General_CP1_CI_AS", "LEFT(A, 0)", 1)]
    [InlineData(SqlTypeCategory.NVarChar, 100, "SQL_Latin1_General_CP1_CI_AS", "SUBSTRING(A, 1, 0)", 1)]
    [InlineData(SqlTypeCategory.VarChar, 500, "Japanese_CI_AS", "UPPER(A)", 1000)]
    [InlineData(SqlTypeCategory.VarChar, 500, "Latin1_General_100_CI_AS_SC_UTF8", "LOWER(A)", 4000)]
    public void Resolve_CollationAwareLengthAndCaseMapping_MatchesEngineMultiplier(
        SqlTypeCategory category, int length, string collationName, string expr, int expectedLength)
    {
        var typesByName = new Dictionary<string, SqlType?>
        {
            ["A"] = new SqlType(category, Length: length, Collation: new Collation(collationName)),
        };

        var result = Resolve(expr, typesByName);

        Assert.Equal(expectedLength, result!.Length);
        Assert.True(result.LengthKnown);
    }

    [Fact]
    public void Resolve_JsonValueAndSoundex_PreserveInputCollation()
    {
        var typesByName = new Dictionary<string, SqlType?>
        {
            ["A"] = new SqlType(SqlTypeCategory.VarChar, Length: 100, Collation: new Collation("Latin1_General_100_CS_AS")),
        };

        var jsonValue = Resolve("JSON_VALUE(A, '$.a')", typesByName);
        var soundex = Resolve("SOUNDEX(A)", typesByName);

        Assert.Equal("Latin1_General_100_CS_AS", jsonValue!.Collation?.Name);
        Assert.Equal("Latin1_General_100_CS_AS", soundex!.Collation?.Name);
    }

    [Fact]
    public void Resolve_ConcatWithLegacyLob_PromotesToMaxAndStringAggRejectsLegacyLob()
    {
        var typesByName = new Dictionary<string, SqlType?>
        {
            ["T"] = new SqlType(SqlTypeCategory.Text),
            ["NT"] = new SqlType(SqlTypeCategory.NText),
        };

        var concatText = Resolve("CONCAT(T, 'b')", typesByName);
        var concatNText = Resolve("CONCAT(NT, 'b')", typesByName);
        var aggText = Resolve("STRING_AGG(T, ',')", typesByName);

        Assert.Equal(SqlTypeCategory.VarChar, concatText!.Category);
        Assert.True(concatText.IsMax);
        Assert.Equal(SqlTypeCategory.NVarChar, concatNText!.Category);
        Assert.True(concatNText.IsMax);
        Assert.Null(aggText);
    }

    [Fact]
    public void Resolve_OversizedBinaryLiteral_PromotesToVarBinaryMax()
    {
        var hex = "0x" + new string('4', 16002);
        var result = Resolve(hex, new Dictionary<string, SqlType?>());

        Assert.Equal(SqlTypeCategory.VarBinary, result!.Category);
        Assert.True(result.IsMax);
        Assert.Null(result.Length);
    }

    [Theory]
    [InlineData("LEFT_SHIFT(A, 1)")]
    [InlineData("RIGHT_SHIFT(A, 1)")]
    [InlineData("SET_BIT(A, 1)")]
    public void Resolve_BitwiseShiftAndSetBitOnVarBinaryMax_CapsAt8000(string expr)
    {
        var typesByName = new Dictionary<string, SqlType?>
        {
            ["A"] = new SqlType(SqlTypeCategory.VarBinary, IsMax: true),
        };

        var result = Resolve(expr, typesByName);

        Assert.Equal(SqlTypeCategory.VarBinary, result!.Category);
        Assert.False(result.IsMax);
        Assert.Equal(8000, result.Length);
    }
}
