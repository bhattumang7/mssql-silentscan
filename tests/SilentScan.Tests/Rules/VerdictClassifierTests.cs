using SilentScan.Core.Catalog;
using SilentScan.Core.Rules;
using SilentScan.Core.TypeInference;
using SilentScan.Tests.Support;
using SilentScan.Verify.Oracle;

namespace SilentScan.Tests.Rules;

public sealed class VerdictClassifierTests
{
    private static readonly Collation SqlCollation = new("SQL_Latin1_General_CP1_CI_AS");
    private static readonly Collation WindowsCollation = new("Latin1_General_CI_AS");

    [Fact]
    public void Classify_VarcharColumnVsNVarcharValue_SqlCollation_ScanForced()
    {

        var column = new SqlType(SqlTypeCategory.VarChar, Length: 20, Collation: SqlCollation);
        var value = new SqlType(SqlTypeCategory.NVarChar, Length: 20);

        Assert.Equal(Verdict.ScanForced, VerdictClassifier.Classify(column, value));
    }

    [Fact]
    public void Classify_VarcharColumnVsNVarcharValue_WindowsCollation_RangeSeek()
    {
        var column = new SqlType(SqlTypeCategory.VarChar, Length: 20, Collation: WindowsCollation);
        var value = new SqlType(SqlTypeCategory.NVarChar, Length: 20);

        Assert.Equal(Verdict.RangeSeek, VerdictClassifier.Classify(column, value));
    }

    [Fact]
    public void Classify_VarcharColumnVsNVarcharValue_UnprobedSqlFamilyCollation_FallsBackToScanForced()
    {

        var column = new SqlType(SqlTypeCategory.VarChar, Length: 20, Collation: new Collation("SQL_Latin1_General_CP1_CS_AS"));
        var value = new SqlType(SqlTypeCategory.NVarChar, Length: 20);

        Assert.Equal(Verdict.ScanForced, VerdictClassifier.Classify(column, value));
    }

    [Theory]
    [InlineData("SQL_Latin1_General_CP437_BIN")]
    [InlineData("SQL_Latin1_General_CP850_BIN")]
    public void Classify_VarcharColumnVsNVarcharValue_SqlBinaryCollationThatKeepsTheComputedRange_IsNotScanForced(string collationName)
    {
        var column = new SqlType(SqlTypeCategory.VarChar, Length: 20, Collation: new Collation(collationName));
        var value = new SqlType(SqlTypeCategory.NVarChar, Length: 20);

        Assert.NotEqual(Verdict.ScanForced, VerdictClassifier.Classify(column, value));
    }

    [Theory]
    [InlineData("SQL_Latin1_General_CP437_BIN2")]
    [InlineData("SQL_Latin1_General_CP850_BIN2")]
    public void Classify_VarcharColumnVsNVarcharValue_SqlBinary2Collation_StaysScanForced(string collationName)
    {
        var column = new SqlType(SqlTypeCategory.VarChar, Length: 20, Collation: new Collation(collationName));
        var value = new SqlType(SqlTypeCategory.NVarChar, Length: 20);

        Assert.Equal(Verdict.ScanForced, VerdictClassifier.Classify(column, value));
    }

    [Fact]
    public void Classify_VarcharColumnVsNVarcharValue_UnprobedWindowsFamilyCollation_FallsBackToRangeSeek()
    {

        var column = new SqlType(SqlTypeCategory.VarChar, Length: 20, Collation: new Collation("French_CI_AS"));
        var value = new SqlType(SqlTypeCategory.NVarChar, Length: 20);

        Assert.Equal(Verdict.RangeSeek, VerdictClassifier.Classify(column, value));
    }

    [Fact]
    public void Classify_ResolvedCollation_NeverLessInformativeThanUnresolvedCollation()
    {

        var unresolvedColumn = new SqlType(SqlTypeCategory.NVarChar, Length: 20);
        var resolvedColumn = new SqlType(SqlTypeCategory.NVarChar, Length: 20, Collation: new Collation("French_CI_AS"));
        var value = new SqlType(SqlTypeCategory.VarChar, Length: 20);

        var unresolvedVerdict = VerdictClassifier.Classify(unresolvedColumn, value);
        var resolvedVerdict = VerdictClassifier.Classify(resolvedColumn, value);

        Assert.NotEqual(Verdict.Unknown, unresolvedVerdict);
        Assert.Equal(unresolvedVerdict, resolvedVerdict);
    }

    [Fact]
    public void Classify_VarcharColumnLikeNVarcharVariable_WindowsCollation_ScanForced()
    {

        var column = new SqlType(SqlTypeCategory.VarChar, Length: 20, Collation: WindowsCollation);
        var value = new SqlType(SqlTypeCategory.NVarChar, Length: 20);

        Assert.Equal(Verdict.ScanForced, VerdictClassifier.Classify(column, value, operatorText: "LIKE"));
    }

    [Fact]
    public void Classify_VarcharColumnLikeNVarcharLiteralPattern_WindowsCollation_StillRangeSeek()
    {

        var column = new SqlType(SqlTypeCategory.VarChar, Length: 20, Collation: WindowsCollation);
        var value = new SqlType(SqlTypeCategory.NVarChar, Length: 20);

        Assert.Equal(Verdict.RangeSeek, VerdictClassifier.Classify(column, value, otherIsLiteral: true, operatorText: "LIKE"));
    }

    [Fact]
    public void Classify_VarcharColumnVsNVarcharColumn_WindowsCollation_StillRangeSeek()
    {

        var column = new SqlType(SqlTypeCategory.VarChar, Length: 20, Collation: WindowsCollation);
        var otherColumn = new SqlType(SqlTypeCategory.NVarChar, Length: 20, Collation: WindowsCollation);

        Assert.Equal(Verdict.RangeSeek, VerdictClassifier.Classify(column, otherColumn));
    }

    [Fact]
    public void Classify_NVarcharColumnVsVarcharValue_DirectionMatters_SeekPreserved()
    {

        var column = new SqlType(SqlTypeCategory.NVarChar, Length: 20, Collation: SqlCollation);
        var value = new SqlType(SqlTypeCategory.VarChar, Length: 20);

        Assert.Equal(Verdict.SeekPreserved, VerdictClassifier.Classify(column, value));
    }

    [Fact]
    public void Classify_VarcharColumnUnresolvedCollation_VsNVarcharValue_Unknown()
    {
        var column = new SqlType(SqlTypeCategory.VarChar, Length: 20, Collation: null);
        var value = new SqlType(SqlTypeCategory.NVarChar, Length: 20);

        Assert.Equal(Verdict.Unknown, VerdictClassifier.Classify(column, value));
    }

    [Fact]
    public void Classify_IntColumnVsBigIntValue_OracleVerifiedSameFamilyWidening_SeekPreserved()
    {

        var column = new SqlType(SqlTypeCategory.Int);
        var value = new SqlType(SqlTypeCategory.BigInt);

        Assert.Equal(Verdict.SeekPreserved, VerdictClassifier.Classify(column, value));
    }

    [Fact]
    public void Classify_IntColumnVsRealValue_ExactVsApproximateNumeric_RangeSeek()
    {

        var column = new SqlType(SqlTypeCategory.Int);
        var value = new SqlType(SqlTypeCategory.Real);

        Assert.Equal(Verdict.RangeSeek, VerdictClassifier.Classify(column, value));
    }

    [Fact]
    public void Classify_TinyIntColumnVsRealValue_DomainFitsExactly_SeekPreserved()
    {

        var column = new SqlType(SqlTypeCategory.TinyInt);
        var value = new SqlType(SqlTypeCategory.Real);

        Assert.Equal(Verdict.SeekPreserved, VerdictClassifier.Classify(column, value));
    }

    [Fact]
    public void Classify_TimeColumnVsDateValue_NotComparableAtAll_OperandClash()
    {

        var column = new SqlType(SqlTypeCategory.Time);
        var value = new SqlType(SqlTypeCategory.Date);

        Assert.Equal(Verdict.OperandClash, VerdictClassifier.Classify(column, value));
    }

    [Fact]
    public void Classify_DateColumnVsDateTimeValue_OracleVerifiedSameFamilyWidening_SeekPreserved()
    {

        var column = new SqlType(SqlTypeCategory.Date);
        var value = new SqlType(SqlTypeCategory.DateTime);

        Assert.Equal(Verdict.SeekPreserved, VerdictClassifier.Classify(column, value));
    }

    [Fact]
    public void Classify_BigIntColumnVsIntValue_ValueConverts_SeekPreserved()
    {
        var column = new SqlType(SqlTypeCategory.BigInt);
        var value = new SqlType(SqlTypeCategory.Int);

        Assert.Equal(Verdict.SeekPreserved, VerdictClassifier.Classify(column, value));
    }

    [Fact]
    public void Classify_SameCategorySameCollation_SeekPreserved()
    {
        var column = new SqlType(SqlTypeCategory.VarChar, Length: 20, Collation: SqlCollation);
        var value = new SqlType(SqlTypeCategory.VarChar, Length: 50, Collation: SqlCollation);

        Assert.Equal(Verdict.SeekPreserved, VerdictClassifier.Classify(column, value));
    }

    [Fact]
    public void Classify_SameCategoryDifferentCollation_OtherNotProvenLiteral_OperandClash()
    {

        var column = new SqlType(SqlTypeCategory.VarChar, Length: 20, Collation: SqlCollation);
        var value = new SqlType(SqlTypeCategory.VarChar, Length: 20, Collation: WindowsCollation);

        Assert.Equal(Verdict.OperandClash, VerdictClassifier.Classify(column, value));
        Assert.Equal(Verdict.OperandClash, VerdictClassifier.Classify(column, value, otherIsLiteral: false));
    }

    [Fact]
    public void Classify_CrossCategoryStringPair_DifferentCollation_OtherNotProvenLiteral_OperandClash()
    {

        var column = new SqlType(SqlTypeCategory.Char, Length: 10, Collation: SqlCollation);
        var value = new SqlType(SqlTypeCategory.VarChar, Length: 10, Collation: WindowsCollation);

        Assert.Equal(Verdict.OperandClash, VerdictClassifier.Classify(column, value));
    }

    [Fact]
    public void Classify_CrossCategoryStringPair_DifferentCollation_OtherIsLiteral_NotOperandClash()
    {

        var column = new SqlType(SqlTypeCategory.Char, Length: 10, Collation: SqlCollation);
        var value = new SqlType(SqlTypeCategory.VarChar, Length: 10, Collation: WindowsCollation);

        Assert.NotEqual(Verdict.OperandClash, VerdictClassifier.Classify(column, value, otherIsLiteral: true));
    }

    [Fact]
    public void Classify_SameCategory_ColumnCollationUnresolved_OtherCollationResolved_Unknown()
    {

        var column = new SqlType(SqlTypeCategory.VarChar, Length: 20, Collation: null);
        var value = new SqlType(SqlTypeCategory.VarChar, Length: 20, Collation: SqlCollation);

        var (verdict, reason) = VerdictClassifier.ClassifyWithReason(column, value, otherIsLiteral: true);

        Assert.Equal(Verdict.Unknown, verdict);
        Assert.Equal("collation-unresolved", reason);
    }

    [Fact]
    public void Classify_SameCategory_ColumnCollationResolved_OtherCollationUnresolved_SeekPreserved()
    {

        var column = new SqlType(SqlTypeCategory.VarChar, Length: 20, Collation: SqlCollation);
        var value = new SqlType(SqlTypeCategory.VarChar, Length: 20, Collation: null);

        Assert.Equal(Verdict.SeekPreserved, VerdictClassifier.Classify(column, value));
    }

    [Fact]
    public void Classify_CrossCategoryStringPair_SameCollation_NoConflict()
    {

        var column = new SqlType(SqlTypeCategory.Char, Length: 10, Collation: SqlCollation);
        var value = new SqlType(SqlTypeCategory.VarChar, Length: 10, Collation: SqlCollation);

        Assert.NotEqual(Verdict.OperandClash, VerdictClassifier.Classify(column, value));
    }

    [Fact]
    public void Classify_SameCategoryDifferentCollation_OtherIsLiteral_ScanForced()
    {

        var column = new SqlType(SqlTypeCategory.VarChar, Length: 20, Collation: SqlCollation);
        var value = new SqlType(SqlTypeCategory.VarChar, Length: 20, Collation: WindowsCollation with { Source = CollationSource.ExplicitCollateClause });

        Assert.Equal(Verdict.ScanForced, VerdictClassifier.Classify(column, value, otherIsLiteral: true));
    }

    [Fact]
    public void Classify_SameCategoryNoCollationInvolved_SeekPreserved()
    {
        var column = new SqlType(SqlTypeCategory.Int);
        var value = new SqlType(SqlTypeCategory.Int);

        Assert.Equal(Verdict.SeekPreserved, VerdictClassifier.Classify(column, value));
    }

    [Fact]
    public void Classify_SameCategoryFacetDifference_VarcharShorterColumnLongerValue_SeekPreserved()
    {

        var column = new SqlType(SqlTypeCategory.VarChar, Length: 10, Collation: SqlCollation);
        var value = new SqlType(SqlTypeCategory.VarChar, Length: 100, Collation: SqlCollation);

        Assert.Equal(Verdict.SeekPreserved, VerdictClassifier.Classify(column, value));
    }

    [Fact]
    public void Classify_SameCategoryFacetDifference_DecimalDifferingPrecisionAndScale_SeekPreserved()
    {

        var column = new SqlType(SqlTypeCategory.Decimal, Precision: 10, Scale: 2);
        var value = new SqlType(SqlTypeCategory.Decimal, Precision: 9, Scale: 8);

        Assert.Equal(Verdict.SeekPreserved, VerdictClassifier.Classify(column, value));
    }

    [Fact]
    public void Classify_NullColumnType_Unknown()
    {
        Assert.Equal(Verdict.Unknown, VerdictClassifier.Classify(null, new SqlType(SqlTypeCategory.Int)));
    }

    [Fact]
    public void Classify_NullOtherType_Unknown()
    {
        Assert.Equal(Verdict.Unknown, VerdictClassifier.Classify(new SqlType(SqlTypeCategory.Int), null));
    }

    [Fact]
    public void Classify_DateTimeColumnVsVarcharValue_DateTimeOutranksVarchar_SeekPreserved()
    {

        var column = new SqlType(SqlTypeCategory.DateTime);
        var value = new SqlType(SqlTypeCategory.VarChar, Length: 10);

        Assert.Equal(Verdict.SeekPreserved, VerdictClassifier.Classify(column, value));
    }

    [Fact]
    public void Classify_VarcharColumnVsDateTimeValue_ColumnConverts_ScanForced()
    {

        var column = new SqlType(SqlTypeCategory.VarChar, Length: 10, Collation: SqlCollation);
        var value = new SqlType(SqlTypeCategory.DateTime);

        Assert.Equal(Verdict.ScanForced, VerdictClassifier.Classify(column, value));
    }

    [Fact]
    public void Classify_BitColumnVsIntLiteral_OracleVerifiedNoConversion_SeekPreserved()
    {

        var column = new SqlType(SqlTypeCategory.Bit);
        var value = new SqlType(SqlTypeCategory.Int);

        Assert.Equal(Verdict.SeekPreserved, VerdictClassifier.Classify(column, value));
    }

    [Fact]
    public void Classify_BitColumnVsBigIntValue_SeekPreserved()
    {
        var column = new SqlType(SqlTypeCategory.Bit);
        var value = new SqlType(SqlTypeCategory.BigInt);

        Assert.Equal(Verdict.SeekPreserved, VerdictClassifier.Classify(column, value));
    }

    [Fact]
    public void Classify_BitColumnVsFloatValue_SeekPreserved()
    {
        var column = new SqlType(SqlTypeCategory.Bit);
        var value = new SqlType(SqlTypeCategory.Float);

        Assert.Equal(Verdict.SeekPreserved, VerdictClassifier.Classify(column, value));
    }

    [Fact]
    public void Classify_BitColumnVsVarcharValue_ValueConvertsNotColumn_SeekPreserved()
    {

        var column = new SqlType(SqlTypeCategory.Bit);
        var value = new SqlType(SqlTypeCategory.VarChar, Length: 5);

        Assert.Equal(Verdict.SeekPreserved, VerdictClassifier.Classify(column, value));
    }

    [Fact]
    public void Classify_CharColumnVsNCharValue_SqlCollation_ScanForced()
    {
        var column = new SqlType(SqlTypeCategory.Char, Length: 10, Collation: SqlCollation);
        var value = new SqlType(SqlTypeCategory.NChar, Length: 10);

        Assert.Equal(Verdict.ScanForced, VerdictClassifier.Classify(column, value));
    }

    [Fact]
    public void Classify_CharColumnVsVarcharValue_SameComparisonType_SeekPreserved()
    {

        var column = new SqlType(SqlTypeCategory.Char, Length: 10, Collation: SqlCollation);
        var value = new SqlType(SqlTypeCategory.VarChar, Length: 10);

        Assert.Equal(Verdict.SeekPreserved, VerdictClassifier.Classify(column, value));
    }

    [Fact]
    public void Classify_NVarcharColumnVsNCharValue_SameComparisonType_SeekPreserved()
    {
        var column = new SqlType(SqlTypeCategory.NVarChar, Length: 10, Collation: WindowsCollation);
        var value = new SqlType(SqlTypeCategory.NChar, Length: 10);

        Assert.Equal(Verdict.SeekPreserved, VerdictClassifier.Classify(column, value));
    }

    [Fact]
    public void Classify_VarcharColumnVsIntValue_ColumnConverts_ScanForced()
    {

        var column = new SqlType(SqlTypeCategory.VarChar, Length: 10, Collation: SqlCollation);
        var value = new SqlType(SqlTypeCategory.Int);

        Assert.Equal(Verdict.ScanForced, VerdictClassifier.Classify(column, value));
    }

    [Fact]
    public void Classify_IntColumnVsVarcharValue_ColumnOutranksValue_SeekPreserved()
    {

        var column = new SqlType(SqlTypeCategory.Int);
        var value = new SqlType(SqlTypeCategory.VarChar, Length: 10);

        Assert.Equal(Verdict.SeekPreserved, VerdictClassifier.Classify(column, value));
    }

    [Fact]
    public void Classify_VarcharColumnVsGuidValue_ColumnConverts_ScanForced()
    {
        var column = new SqlType(SqlTypeCategory.VarChar, Length: 36, Collation: SqlCollation);
        var value = new SqlType(SqlTypeCategory.UniqueIdentifier);

        Assert.Equal(Verdict.ScanForced, VerdictClassifier.Classify(column, value));
    }

    [Fact]
    public void Classify_SqlVariantColumnVsInModelValue_HighestPrecedence_SeekPreserved()
    {

        var column = new SqlType(SqlTypeCategory.SqlVariant);
        var value = new SqlType(SqlTypeCategory.VarChar, Length: 10, Collation: SqlCollation);

        Assert.Equal(Verdict.SeekPreserved, VerdictClassifier.Classify(column, value));
    }

    [Fact]
    public void Classify_InModelColumnVsSqlVariantValue_HighestPrecedence_ScanForced()
    {

        var column = new SqlType(SqlTypeCategory.Int);
        var value = new SqlType(SqlTypeCategory.SqlVariant);

        Assert.Equal(Verdict.ScanForced, VerdictClassifier.Classify(column, value));
    }

    [Fact]
    public void Classify_SqlVariantColumnVsSqlVariantValue_BothOutOfModel_Unknown()
    {

        var column = new SqlType(SqlTypeCategory.SqlVariant);
        var value = new SqlType(SqlTypeCategory.SqlVariant);

        Assert.Equal(Verdict.Unknown, VerdictClassifier.Classify(column, value));
    }

    [Fact]
    public void Classify_SqlVariantColumnVsXmlValue_BothOutOfModel_Unknown()
    {

        var column = new SqlType(SqlTypeCategory.SqlVariant);
        var value = new SqlType(SqlTypeCategory.Xml);

        Assert.Equal(Verdict.Unknown, VerdictClassifier.Classify(column, value));
    }

    [Fact]
    public void Classify_XmlColumn_NotComparable_Unknown()
    {
        var column = new SqlType(SqlTypeCategory.Xml);
        var value = new SqlType(SqlTypeCategory.VarChar, Length: 10, Collation: SqlCollation);

        Assert.Equal(Verdict.Unknown, VerdictClassifier.Classify(column, value));
    }

    [Fact]
    public void Classify_XmlColumnVsXmlValue_SameCategoryStillOutOfModel_Unknown()
    {

        var column = new SqlType(SqlTypeCategory.Xml);
        var value = new SqlType(SqlTypeCategory.Xml);

        Assert.Equal(Verdict.Unknown, VerdictClassifier.Classify(column, value));
    }

    [Fact]
    public void Classify_GeometryColumnVsGeometryValue_NowOutOfModel_Unknown()
    {

        var column = new SqlType(SqlTypeCategory.Geometry);
        var value = new SqlType(SqlTypeCategory.Geometry);

        Assert.Equal(Verdict.Unknown, VerdictClassifier.Classify(column, value));
    }

    [Fact]
    public void Classify_GeometryColumnVsIntValue_NowOutOfModel_Unknown()
    {

        var column = new SqlType(SqlTypeCategory.Geometry);
        var value = new SqlType(SqlTypeCategory.Int);

        Assert.Equal(Verdict.Unknown, VerdictClassifier.Classify(column, value));
    }

    [Fact]
    public void Classify_GeographyColumnVsGeographyValue_NowOutOfModel_Unknown()
    {

        var column = new SqlType(SqlTypeCategory.Geography);
        var value = new SqlType(SqlTypeCategory.Geography);

        Assert.Equal(Verdict.Unknown, VerdictClassifier.Classify(column, value));
    }

    [Fact]
    public void Classify_HierarchyIdColumnVsHierarchyIdValue_EngineSupportsComparison_SeekPreserved()
    {

        var column = new SqlType(SqlTypeCategory.HierarchyId);
        var value = new SqlType(SqlTypeCategory.HierarchyId);

        Assert.Equal(Verdict.SeekPreserved, VerdictClassifier.Classify(column, value));
    }

    [Fact]
    public void Classify_SqlVariantColumnVsSqlVariantValue_SameCategoryStillOutOfModel_Unknown()
    {
        var column = new SqlType(SqlTypeCategory.SqlVariant);
        var value = new SqlType(SqlTypeCategory.SqlVariant);

        Assert.Equal(Verdict.Unknown, VerdictClassifier.Classify(column, value));
    }

    [Fact]
    public void Classify_TextColumnVsTextValue_SameCategoryStillOutOfModel_Unknown()
    {
        var column = new SqlType(SqlTypeCategory.Text);
        var value = new SqlType(SqlTypeCategory.Text);

        Assert.Equal(Verdict.Unknown, VerdictClassifier.Classify(column, value));
    }

    [Fact]
    public void Classify_UniqueIdentifierColumnVsVarcharValue_ValueConverts_SeekPreserved()
    {

        var column = new SqlType(SqlTypeCategory.UniqueIdentifier);
        var value = new SqlType(SqlTypeCategory.VarChar, Length: 36);

        Assert.Equal(Verdict.SeekPreserved, VerdictClassifier.Classify(column, value));
    }

    [Fact]
    public void Classify_VarBinaryColumnVsTimestampValue_OracleVerified_ScanForced()
    {

        var column = new SqlType(SqlTypeCategory.VarBinary, Length: 8);
        var value = new SqlType(SqlTypeCategory.Timestamp);

        Assert.Equal(Verdict.ScanForced, VerdictClassifier.Classify(column, value));
    }

    [Fact]
    public void Classify_TimestampColumnVsVarBinaryValue_DirectionMatters_SeekPreserved()
    {
        var column = new SqlType(SqlTypeCategory.Timestamp);
        var value = new SqlType(SqlTypeCategory.VarBinary, Length: 8);

        Assert.Equal(Verdict.SeekPreserved, VerdictClassifier.Classify(column, value));
    }

    [Fact]
    public void Classify_BinaryColumnVsVarBinaryValue_SameComparisonType_SeekPreserved()
    {

        var column = new SqlType(SqlTypeCategory.Binary, Length: 16);
        var value = new SqlType(SqlTypeCategory.VarBinary, Length: 16);

        Assert.Equal(Verdict.SeekPreserved, VerdictClassifier.Classify(column, value));
    }

    [Theory]
    [MemberData(nameof(AllMatrixEntries))]
    public void Classify_NeverDisagreesWithItsOwnOracleProbedMatrix(
        SqlTypeCategory columnCategory, SqlTypeCategory otherCategory, string? collationName, bool columnConverts, bool compileFailed, bool dynamicRangeSeekAvailable)
    {

        var entry = new TypePairProbeResult(columnCategory, otherCategory, collationName, columnConverts, compileFailed, dynamicRangeSeekAvailable);
        var columnType = BuildProbedType(entry.ColumnCategory, entry.CollationName);
        var otherType = BuildProbedType(entry.OtherCategory, entry.CollationName);

        var actual = VerdictClassifier.Classify(columnType, otherType);

        if (entry.CompileFailed)
        {
            Assert.Equal(Verdict.OperandClash, actual);
        }
        else if (!entry.ColumnConverts)
        {
            Assert.Equal(Verdict.SeekPreserved, actual);
        }
        else
        {
            Assert.Equal(entry.DynamicRangeSeekAvailable ? Verdict.RangeSeek : Verdict.ScanForced, actual);
        }
    }

    public static TheoryData<SqlTypeCategory, SqlTypeCategory, string?, bool, bool, bool> AllMatrixEntries()
    {
        var data = new TheoryData<SqlTypeCategory, SqlTypeCategory, string?, bool, bool, bool>();
        foreach (var e in TypePairProbeSnapshot.Entries)
        {
            data.Add(e.ColumnCategory, e.OtherCategory, e.CollationName, e.ColumnConverts, e.CompileFailed, e.DynamicRangeSeekAvailable);
        }

        return data;
    }

    private static SqlType BuildProbedType(SqlTypeCategory category, string? collationName)
    {
        int? length = category switch
        {
            SqlTypeCategory.Char or SqlTypeCategory.VarChar or SqlTypeCategory.NChar or SqlTypeCategory.NVarChar => 40,
            SqlTypeCategory.Binary or SqlTypeCategory.VarBinary => 16,
            _ => null,
        };
        var isDecimal = category == SqlTypeCategory.Decimal;
        return new SqlType(
            category,
            Length: length,
            Precision: isDecimal ? 18 : null,
            Scale: isDecimal ? 4 : null,
            Collation: collationName is null ? null : new Collation(collationName));
    }

    [Fact]
    public void ClassifyWithReason_UnresolvedColumnType_ReasonIsOperandTypeUnresolved()
    {
        var (verdict, reason) = VerdictClassifier.ClassifyWithReason(null, new SqlType(SqlTypeCategory.Int));

        Assert.Equal(Verdict.Unknown, verdict);
        Assert.Equal("operand-type-unresolved", reason);
    }

    [Fact]
    public void ClassifyWithReason_UnresolvedOtherType_ReasonIsOperandTypeUnresolved()
    {
        var (verdict, reason) = VerdictClassifier.ClassifyWithReason(new SqlType(SqlTypeCategory.Int), null);

        Assert.Equal(Verdict.Unknown, verdict);
        Assert.Equal("operand-type-unresolved", reason);
    }

    [Fact]
    public void ClassifyWithReason_OutOfModelColumnCategory_ReasonNamesTheCategory()
    {
        var column = new SqlType(SqlTypeCategory.UserDefined);
        var value = new SqlType(SqlTypeCategory.Int);

        var (verdict, reason) = VerdictClassifier.ClassifyWithReason(column, value);

        Assert.Equal(Verdict.Unknown, verdict);
        Assert.Equal("out-of-model-category:UserDefined", reason);
    }

    [Fact]
    public void ClassifyWithReason_OutOfModelOtherCategory_ReasonNamesTheCategory()
    {

        var column = new SqlType(SqlTypeCategory.Int);
        var value = new SqlType(SqlTypeCategory.UserDefined);

        var (verdict, reason) = VerdictClassifier.ClassifyWithReason(column, value);

        Assert.Equal(Verdict.Unknown, verdict);
        Assert.Equal("out-of-model-category:UserDefined", reason);
    }

    [Fact]
    public void ClassifyWithReason_VarcharColumnUnresolvedCollation_ReasonIsNoProbedMatrixCell()
    {
        var column = new SqlType(SqlTypeCategory.VarChar, Length: 20, Collation: null);
        var value = new SqlType(SqlTypeCategory.NVarChar, Length: 20);

        var (verdict, reason) = VerdictClassifier.ClassifyWithReason(column, value);

        Assert.Equal(Verdict.Unknown, verdict);
        Assert.Equal("no-probed-matrix-cell", reason);
    }

    [Fact]
    public void ClassifyWithReason_NonUnknownVerdict_ReasonIsNull()
    {
        var column = new SqlType(SqlTypeCategory.VarChar, Length: 20, Collation: new Collation("Latin1_General_CI_AS"));
        var value = new SqlType(SqlTypeCategory.VarChar, Length: 20, Collation: new Collation("Latin1_General_CI_AS"));

        var (verdict, reason) = VerdictClassifier.ClassifyWithReason(column, value);

        Assert.Equal(Verdict.SeekPreserved, verdict);
        Assert.Null(reason);
    }

    [Fact]
    public void Classify_BoundedColumnVsMaxValue_SqlCollation_RangeSeek()
    {

        var column = new SqlType(SqlTypeCategory.VarChar, Length: 50, Collation: new Collation("SQL_Latin1_General_CP1_CI_AS"));
        var value = new SqlType(SqlTypeCategory.VarChar, IsMax: true, Collation: new Collation("SQL_Latin1_General_CP1_CI_AS"));

        Assert.Equal(Verdict.RangeSeek, VerdictClassifier.Classify(column, value));
    }

    [Fact]
    public void Classify_BoundedColumnVsMaxValue_WindowsCollation_RangeSeek()
    {

        var column = new SqlType(SqlTypeCategory.VarChar, Length: 50, Collation: new Collation("Latin1_General_CI_AS"));
        var value = new SqlType(SqlTypeCategory.VarChar, IsMax: true, Collation: new Collation("Latin1_General_CI_AS"));

        Assert.Equal(Verdict.RangeSeek, VerdictClassifier.Classify(column, value));
    }

    [Fact]
    public void Classify_BoundedColumnVsMaxValue_UnresolvedCollation_StillRangeSeek()
    {

        var column = new SqlType(SqlTypeCategory.VarChar, Length: 50, Collation: null);
        var value = new SqlType(SqlTypeCategory.VarChar, IsMax: true, Collation: null);

        Assert.Equal(Verdict.RangeSeek, VerdictClassifier.Classify(column, value));
    }

    [Fact]
    public void Classify_BothMaxSameCategory_SameCollation_SeekPreserved()
    {

        var column = new SqlType(SqlTypeCategory.VarChar, IsMax: true, Collation: new Collation("SQL_Latin1_General_CP1_CI_AS"));
        var value = new SqlType(SqlTypeCategory.VarChar, IsMax: true, Collation: new Collation("SQL_Latin1_General_CP1_CI_AS"));

        Assert.Equal(Verdict.SeekPreserved, VerdictClassifier.Classify(column, value));
    }

    [Theory]
    [InlineData("SQL_Latin1_General_CP1_CI_AS")]
    [InlineData("Latin1_General_CI_AS")]
    [InlineData(null)]
    public void Classify_MaxColumnVsBoundedValue_SeekPreserved(string? collationName)
    {
        var collation = collationName is null ? null : new Collation(collationName);
        var column = new SqlType(SqlTypeCategory.VarChar, IsMax: true, Collation: collation);
        var value = new SqlType(SqlTypeCategory.VarChar, Length: 50, Collation: collation);

        Assert.Equal(Verdict.SeekPreserved, VerdictClassifier.Classify(column, value));
    }

    [Fact]
    public void ClassifyWithReason_BoundedColumnVsMaxColumn_IsUnknownBecauseThePlanDependsOnTheJoinStrategy()
    {
        var column = new SqlType(SqlTypeCategory.VarChar, Length: 50, Collation: new Collation("SQL_Latin1_General_CP1_CI_AS"));
        var other = new SqlType(SqlTypeCategory.VarChar, IsMax: true, Collation: new Collation("SQL_Latin1_General_CP1_CI_AS"));

        var (verdict, reason) = VerdictClassifier.ClassifyWithReason(column, other, otherIsColumn: true);

        Assert.Equal(Verdict.Unknown, verdict);
        Assert.Equal("max-length-column-comparison", reason);
    }

    [Fact]
    public void ClassifyWithReason_BoundedColumnVsMaxValue_StaysRangeSeekWhenTheOtherSideIsNotAColumn()
    {
        var column = new SqlType(SqlTypeCategory.VarChar, Length: 50, Collation: new Collation("SQL_Latin1_General_CP1_CI_AS"));
        var other = new SqlType(SqlTypeCategory.VarChar, IsMax: true, Collation: new Collation("SQL_Latin1_General_CP1_CI_AS"));

        Assert.Equal(Verdict.RangeSeek, VerdictClassifier.ClassifyWithReason(column, other, otherIsColumn: false).Verdict);
    }

    public static TheoryData<SqlTypeCategory, int?, int?, SqlTypeCategory, string?, Verdict> DecimalAgainstApproximateCases() => new()
    {
        { SqlTypeCategory.Decimal, 1, 0, SqlTypeCategory.Float, "=", Verdict.SeekPreserved },
        { SqlTypeCategory.Decimal, 15, 0, SqlTypeCategory.Float, "=", Verdict.SeekPreserved },
        { SqlTypeCategory.Decimal, 15, 0, SqlTypeCategory.Float, "<", Verdict.RangeSeek },
        { SqlTypeCategory.Decimal, 15, 0, SqlTypeCategory.Float, "IN", Verdict.SeekPreserved },
        { SqlTypeCategory.Decimal, 16, 0, SqlTypeCategory.Float, "=", Verdict.RangeSeek },
        { SqlTypeCategory.Decimal, 38, 0, SqlTypeCategory.Float, "=", Verdict.RangeSeek },
        { SqlTypeCategory.Decimal, 10, 2, SqlTypeCategory.Float, "=", Verdict.RangeSeek },
        { SqlTypeCategory.Decimal, 15, 1, SqlTypeCategory.Float, "=", Verdict.RangeSeek },
        { SqlTypeCategory.Decimal, 7, 0, SqlTypeCategory.Real, "=", Verdict.SeekPreserved },
        { SqlTypeCategory.Decimal, 8, 0, SqlTypeCategory.Real, "=", Verdict.RangeSeek },
        { SqlTypeCategory.Decimal, 15, 0, SqlTypeCategory.Real, "=", Verdict.RangeSeek },
        { SqlTypeCategory.Decimal, null, null, SqlTypeCategory.Float, "=", Verdict.RangeSeek },
        { SqlTypeCategory.Decimal, 10, 0, SqlTypeCategory.Float, "LIKE", Verdict.ScanForced },
        { SqlTypeCategory.Decimal, 10, 0, SqlTypeCategory.Float, "<>", Verdict.SeekPreserved },
        { SqlTypeCategory.Decimal, 10, 0, SqlTypeCategory.Float, "<=", Verdict.RangeSeek },
        { SqlTypeCategory.Decimal, 10, 0, SqlTypeCategory.Float, ">=", Verdict.RangeSeek },
        { SqlTypeCategory.Decimal, 10, 0, SqlTypeCategory.Float, "!<", Verdict.RangeSeek },
        { SqlTypeCategory.Decimal, 10, 0, SqlTypeCategory.Float, "!>", Verdict.RangeSeek },
        { SqlTypeCategory.Decimal, 10, 0, SqlTypeCategory.Float, "NOT IN", Verdict.RangeSeek },
        { SqlTypeCategory.Decimal, 10, 0, SqlTypeCategory.Float, "IS DISTINCT FROM", Verdict.RangeSeek },
        { SqlTypeCategory.Decimal, 10, 0, SqlTypeCategory.Float, null, Verdict.SeekPreserved },
        { SqlTypeCategory.Decimal, 16, 0, SqlTypeCategory.Float, "NOT IN", Verdict.RangeSeek },
        { SqlTypeCategory.Decimal, 15, null, SqlTypeCategory.Float, "=", Verdict.RangeSeek },
        { SqlTypeCategory.Decimal, null, 0, SqlTypeCategory.Float, "=", Verdict.RangeSeek },
        { SqlTypeCategory.Decimal, null, 0, SqlTypeCategory.Real, "=", Verdict.RangeSeek },
        { SqlTypeCategory.BigInt, null, null, SqlTypeCategory.Float, "=", Verdict.RangeSeek },
        { SqlTypeCategory.Money, null, null, SqlTypeCategory.Float, "=", Verdict.RangeSeek },
        { SqlTypeCategory.Int, null, null, SqlTypeCategory.Real, "=", Verdict.RangeSeek },
        { SqlTypeCategory.Int, null, null, SqlTypeCategory.Float, "=", Verdict.SeekPreserved },
        { SqlTypeCategory.Int, null, null, SqlTypeCategory.Float, "<", Verdict.RangeSeek },
        { SqlTypeCategory.Int, null, null, SqlTypeCategory.Float, ">=", Verdict.RangeSeek },
        { SqlTypeCategory.Int, null, null, SqlTypeCategory.Float, "<>", Verdict.SeekPreserved },
        { SqlTypeCategory.Int, null, null, SqlTypeCategory.Float, "IN", Verdict.SeekPreserved },
    };

    [Theory]
    [MemberData(nameof(DecimalAgainstApproximateCases))]
    public void Classify_DecimalColumnVsApproximateValue_SeeksDirectlyOnlyWhenTheConversionIsExactAndIntegral(
        SqlTypeCategory columnCategory, int? precision, int? scale, SqlTypeCategory otherCategory, string? operatorText, Verdict expected)
    {
        var column = new SqlType(columnCategory, Precision: precision, Scale: scale);
        var other = new SqlType(otherCategory);

        Assert.Equal(expected, VerdictClassifier.Classify(column, other, operatorText: operatorText));
    }

    [Theory]
    [InlineData("float(1)", SqlTypeCategory.Real)]
    [InlineData("float(24)", SqlTypeCategory.Real)]
    [InlineData("real", SqlTypeCategory.Real)]
    [InlineData("float(25)", SqlTypeCategory.Float)]
    [InlineData("float(53)", SqlTypeCategory.Float)]
    [InlineData("float", SqlTypeCategory.Float)]
    public void FloatWithAtMost24MantissaBitsResolvesToRealBeforeTheClassifierSeesIt(string syntax, SqlTypeCategory expected)
    {
        var parser = new Microsoft.SqlServer.TransactSql.ScriptDom.TSql160Parser(initialQuotedIdentifiers: true);
        var fragment = parser.Parse(new StringReader($"DECLARE @x {syntax};"), out var errors);
        Assert.Empty(errors);
        var declare = (Microsoft.SqlServer.TransactSql.ScriptDom.DeclareVariableStatement)((Microsoft.SqlServer.TransactSql.ScriptDom.TSqlScript)fragment).Batches[0].Statements[0];

        Assert.Equal(expected, SilentScan.Core.Parsing.SqlTypeReferenceResolver.Resolve(declare.Declarations[0].DataType, columnCollation: null)!.Category);
    }

    [Theory]
    [InlineData(4001, 10, Verdict.ScanForced)]
    [InlineData(5000, 4000, Verdict.ScanForced)]
    [InlineData(4000, 10, Verdict.RangeSeek)]
    public void Classify_OverlongVarcharColumnVsAnyNVarcharValue_ForcesAScan(int columnLength, int valueLength, Verdict expected)
    {
        var column = new SqlType(SqlTypeCategory.VarChar, Length: columnLength, Collation: WindowsCollation);
        var value = new SqlType(SqlTypeCategory.NVarChar, Length: valueLength);

        Assert.Equal(expected, VerdictClassifier.Classify(column, value));
    }

    [Fact]
    public void Classify_LikeWithExplicitCollation_AndUnicodeUtf8Equivalence_MatchSqlServer()
    {
        var ciCol = new SqlType(SqlTypeCategory.VarChar, Length: 50, Collation: new Collation("Latin1_General_CI_AS"));
        var csExplicit = new SqlType(SqlTypeCategory.VarChar, Length: 50, Collation: new Collation("Latin1_General_CS_AS", CollationSource.ExplicitCollateClause));
        Assert.Equal(Verdict.ScanForced, VerdictClassifier.Classify(ciCol, csExplicit, otherIsLiteral: false, operatorText: "LIKE"));

        var nCiAi = new SqlType(SqlTypeCategory.NVarChar, Length: 50, Collation: new Collation("Latin1_General_CI_AI"));
        var nCsExplicit = new SqlType(SqlTypeCategory.NVarChar, Length: 50, Collation: new Collation("Latin1_General_CS_AS", CollationSource.ExplicitCollateClause));
        Assert.Equal(Verdict.ScanForced, VerdictClassifier.Classify(nCiAi, nCsExplicit, otherIsLiteral: false, operatorText: "LIKE"));

        var nUtf8 = new SqlType(SqlTypeCategory.NVarChar, Length: 50, Collation: new Collation("Latin1_General_100_CI_AS_SC_UTF8"));
        var nPlain = new SqlType(SqlTypeCategory.NVarChar, Length: 50, Collation: new Collation("Latin1_General_100_CI_AS_SC"));
        Assert.False(VerdictClassifier.HasGenuineCollationMismatch(nUtf8, nPlain));
        Assert.Equal(Verdict.SeekPreserved, VerdictClassifier.Classify(nUtf8, nPlain));
    }

    [Theory]
    [InlineData(SqlTypeCategory.VarChar, true)]
    [InlineData(SqlTypeCategory.NVarChar, true)]
    [InlineData(SqlTypeCategory.VarBinary, true)]
    [InlineData(SqlTypeCategory.Timestamp, false)]
    public void Classify_SqlVariantWithLargeObjectOrTimestamp_OperandClash(SqlTypeCategory otherCategory, bool isMax)
    {
        var variant = new SqlType(SqlTypeCategory.SqlVariant);
        var other = new SqlType(otherCategory, IsMax: isMax);

        Assert.Equal(Verdict.OperandClash, VerdictClassifier.Classify(variant, other));
        Assert.Equal(Verdict.OperandClash, VerdictClassifier.Classify(other, variant));
    }

    [Fact]
    public void Classify_LowercaseLikeAndInOperators_MatchUppercaseBehavior()
    {
        var intCol = new SqlType(SqlTypeCategory.Int);
        var strVal = new SqlType(SqlTypeCategory.VarChar, Length: 10);
        Assert.Equal(Verdict.ScanForced, VerdictClassifier.Classify(intCol, strVal, operatorText: "like"));

        var decCol = new SqlType(SqlTypeCategory.Decimal, Precision: 15, Scale: 0);
        var floatVal = new SqlType(SqlTypeCategory.Float);
        Assert.Equal(Verdict.SeekPreserved, VerdictClassifier.Classify(decCol, floatVal, operatorText: "in"));
    }

    [Fact]
    public void Classify_CrossCategoryBoundedColumnVsMaxValue_RangeSeek()
    {
        var nv20 = new SqlType(SqlTypeCategory.NVarChar, Length: 20, Collation: WindowsCollation);
        var vmax = new SqlType(SqlTypeCategory.VarChar, IsMax: true, Collation: WindowsCollation);
        Assert.Equal(Verdict.RangeSeek, VerdictClassifier.Classify(nv20, vmax));

        var vb20 = new SqlType(SqlTypeCategory.VarBinary, Length: 20);
        var vbmax = new SqlType(SqlTypeCategory.VarBinary, IsMax: true);
        Assert.Equal(Verdict.RangeSeek, VerdictClassifier.Classify(vb20, vbmax));

        var nchar20 = new SqlType(SqlTypeCategory.NChar, Length: 20, Collation: WindowsCollation);
        var nvmax = new SqlType(SqlTypeCategory.NVarChar, IsMax: true, Collation: WindowsCollation);
        Assert.Equal(Verdict.RangeSeek, VerdictClassifier.Classify(nchar20, nvmax));
    }

    [Theory]
    [InlineData(SqlTypeCategory.Int, SqlTypeCategory.NVarChar)]
    [InlineData(SqlTypeCategory.SmallInt, SqlTypeCategory.VarChar)]
    [InlineData(SqlTypeCategory.DateTime, SqlTypeCategory.VarChar)]
    [InlineData(SqlTypeCategory.Money, SqlTypeCategory.NVarChar)]
    [InlineData(SqlTypeCategory.UniqueIdentifier, SqlTypeCategory.VarChar)]
    public void Classify_NonStringColumnVsMaxValue_SeekPreservedBecauseTheValueBecomesTheColumnType(SqlTypeCategory columnCategory, SqlTypeCategory valueCategory)
    {
        var value = new SqlType(valueCategory, IsMax: true, Collation: WindowsCollation);
        Assert.Equal(Verdict.SeekPreserved, VerdictClassifier.Classify(new SqlType(columnCategory), value, operatorText: "="));
    }

    [Fact]
    public void Classify_Cp437BinaryVarcharColumnVsNVarcharValue_RangeSeek()
    {
        var cp437Col = new SqlType(SqlTypeCategory.VarChar, Length: 20, Collation: new Collation("SQL_Latin1_General_CP437_BIN"));
        var nv = new SqlType(SqlTypeCategory.NVarChar, Length: 20, Collation: new Collation("SQL_Latin1_General_CP437_BIN"));
        Assert.Equal(Verdict.RangeSeek, VerdictClassifier.Classify(cp437Col, nv));
    }
}
