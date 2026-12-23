using SilentScan.Core.Catalog;
using SilentScan.Core.Lineage;
using SilentScan.Core.Parsing;
using SilentScan.Core.Predicates;

namespace SilentScan.Tests.Predicates;

public sealed partial class NonSargablePredicateScannerTests
{
    private static readonly string FixturesDir = Path.Combine(AppContext.BaseDirectory, "fixtures", "tier1");

    private static IReadOnlyList<SargabilityFinding> ScanFixture(string fileName)
    {
        var path = Path.Combine(FixturesDir, fileName);
        var result = SqlScriptParser.ParseFile(path);
        Assert.False(result.HasErrors, string.Join("; ", result.Errors.Select(e => e.Message)));
        return NonSargablePredicateScanner.Scan(result);
    }

    private static IReadOnlyList<SargabilityFinding> ScanSql(string sql)
    {
        var result = SqlScriptParser.ParseText("test.sql", sql);
        Assert.False(result.HasErrors, string.Join("; ", result.Errors.Select(e => e.Message)));
        return NonSargablePredicateScanner.Scan(result);
    }

    private static IReadOnlyList<SargabilityFinding> ScanSqlWithCatalog(string sql)
    {
        var result = SqlScriptParser.ParseText("test.sql", sql);
        Assert.False(result.HasErrors, string.Join("; ", result.Errors.Select(e => e.Message)));

        var catalog = CatalogBuilder.Build([result]);
        var lineage = LineageResolver.Resolve(catalog, [result]);
        return NonSargablePredicateScanner.Scan(result, catalog, lineage);
    }

    [Fact]
    public void FunctionWrappedColumn_YearOnColumn_Fires()
    {
        var findings = ScanFixture("FUNCTION_WRAPPED_COLUMN_fires.sql");

        var finding = Assert.Single(findings);
        Assert.Equal(SargabilityFindingKind.DateFunctionOnColumn, finding.Kind);
        Assert.Equal("SomeDate", finding.ColumnName);
        Assert.Equal("YEAR", finding.Detail);
    }

    [Fact]
    public void FunctionWrappedColumn_IsNullOnColumn_Fires()
    {
        var findings = ScanFixture("FUNCTION_WRAPPED_COLUMN_isnull_fires.sql");

        var finding = Assert.Single(findings);
        Assert.Equal(SargabilityFindingKind.FunctionWrappedColumn, finding.Kind);
        Assert.Equal("Age", finding.ColumnName);
        Assert.Equal("ISNULL", finding.Detail);
    }

    [Fact]
    public void FunctionWrappedColumn_SargableDateRange_DoesNotFire()
    {
        var findings = ScanFixture("FUNCTION_WRAPPED_COLUMN_clean.sql");

        Assert.Empty(findings);
    }

    [Fact]
    public void CastOnColumn_CastWrappingColumnInBetween_Fires()
    {
        var findings = ScanFixture("CAST_CONVERT_ON_COLUMN_fires.sql");

        var finding = Assert.Single(findings);
        Assert.Equal(SargabilityFindingKind.CastOrConvertOnColumn, finding.Kind);
        Assert.Equal("CreatedDate", finding.ColumnName);
        Assert.Equal("CAST", finding.Detail);
    }

    [Fact]
    public void FunctionWrappedColumn_IsNullSargableRewrite_DoesNotFire()
    {

        var findings = ScanFixture("FUNCTION_WRAPPED_COLUMN_isnull_clean.sql");

        Assert.Empty(findings);
    }

    [Fact]
    public void CastOnColumn_NoOpCastToSameCategory_DoesNotFire()
    {
        var sql = """
            CREATE TABLE dbo.Orders (OrderId INT NOT NULL PRIMARY KEY, Quantity INT NOT NULL);
            GO
            CREATE INDEX IX_Orders_Quantity ON dbo.Orders(Quantity);
            GO
            SELECT OrderId FROM dbo.Orders WHERE CAST(Quantity AS INT) = 5;
            """;
        var findings = ScanSqlWithCatalog(sql);

        Assert.Empty(findings);
    }

    [Theory]
    [InlineData("IIF(1 = 1, Quantity, 0) = 5", null, null)]
    [InlineData("IIF(1 = 0, 0, Quantity) = 5", null, null)]
    [InlineData("CASE WHEN 1 = 1 THEN Quantity END = 5", null, null)]
    [InlineData("CASE WHEN 1 = 0 THEN 0 WHEN 1 = 1 THEN Quantity ELSE 0 END = 5", null, null)]
    [InlineData("CASE 1 WHEN 1 THEN Quantity ELSE 0 END = 5", null, null)]
    [InlineData("CASE WHEN @p = 1 THEN Quantity ELSE Quantity END = 5", null, null)]
    [InlineData("COALESCE(Quantity, Quantity) = 5", null, null)]
    [InlineData("CHOOSE(2, 0, Quantity) = 5", null, null)]
    [InlineData("NULLIF(Quantity, NULL) = 5", null, null)]
    [InlineData("CAST(ISNULL(Quantity, 0) AS BIGINT) = 5", null, null)]
    [InlineData("CAST(IIF(1 = 1, Quantity, 0) AS BIGINT) = 5", null, null)]
    [InlineData("IIF(@p = 1, Quantity, 0) = 5", SargabilityFindingKind.FunctionWrappedColumn, "IIF")]
    [InlineData("IIF(1 = 1 AND @p = 1, Quantity, 0) = 5", SargabilityFindingKind.FunctionWrappedColumn, "IIF")]
    [InlineData("CASE WHEN @p = 1 THEN Quantity END = 5", SargabilityFindingKind.FunctionWrappedColumn, "CASE")]
    [InlineData("CASE WHEN 1 = 1 THEN ABS(Quantity) END = 5", SargabilityFindingKind.FunctionWrappedColumn, "CASE")]
    [InlineData("COALESCE(Quantity, 0) = 5", SargabilityFindingKind.FunctionWrappedColumn, "COALESCE")]
    [InlineData("NULLIF(Quantity, 0) = 5", SargabilityFindingKind.FunctionWrappedColumn, "NULLIF")]
    [InlineData("IIF(1 = 1, Label, 0) = '5'", SargabilityFindingKind.FunctionWrappedColumn, "IIF")]
    [InlineData("CAST(ISNULL(Backorder, 0) AS BIGINT) = 5", SargabilityFindingKind.CastOrConvertOnColumn, "CAST")]
    [InlineData("ISNULL(Quantity, 0) = 5", null, null)]
    [InlineData("ISNULL(NULL, Backorder) = 5", null, null)]
    [InlineData("ISNULL(Backorder, 0) = 5", SargabilityFindingKind.FunctionWrappedColumn, "ISNULL")]
    [InlineData("ISNULL(Quantity + 1, 0) = 5", SargabilityFindingKind.FunctionWrappedColumn, "ISNULL")]
    [InlineData("ISNULL(@p, Quantity) = 5", SargabilityFindingKind.FunctionWrappedColumn, "ISNULL")]
    public void WrapperThatTheEngineReducesToTheBareColumn_DoesNotFire(string predicate, SargabilityFindingKind? expectedKind, string? expectedDetail)
    {
        var sql = $"""
            CREATE TABLE dbo.Orders (OrderId INT NOT NULL PRIMARY KEY, Quantity INT NOT NULL, Backorder INT NULL, Label VARCHAR(10) NOT NULL);
            GO
            CREATE INDEX IX_Orders_Quantity ON dbo.Orders(Quantity);
            CREATE INDEX IX_Orders_Backorder ON dbo.Orders(Backorder);
            CREATE INDEX IX_Orders_Label ON dbo.Orders(Label);
            GO
            CREATE PROCEDURE dbo.Find @p INT AS SELECT OrderId FROM dbo.Orders WHERE {predicate};
            """;

        var findings = ScanSqlWithCatalog(sql);

        if (expectedKind is null)
        {
            Assert.Empty(findings);
            return;
        }

        var finding = Assert.Single(findings);
        Assert.Equal(expectedKind, finding.Kind);
        Assert.Equal(expectedDetail, finding.Detail);
    }

    [Theory]
    [InlineData("LEFT JOIN dbo.Orders p ON p.OrderId = o.OrderId WHERE ISNULL(p.Quantity, 0) = 5", 1)]
    [InlineData("LEFT JOIN dbo.Orders p ON p.OrderId = o.OrderId AND ISNULL(p.Quantity, 0) = 5", 0)]
    [InlineData("LEFT JOIN dbo.Orders p ON p.OrderId = o.OrderId WHERE ISNULL(o.Quantity, 0) = 5", 0)]
    public void IsNullOnAColumnAnOuterJoinSuppliesNullsForStillWrapsIt(string tail, int expected)
    {
        var sql = $"""
            CREATE TABLE dbo.Orders (OrderId INT NOT NULL PRIMARY KEY, Quantity INT NOT NULL);
            GO
            CREATE INDEX IX_Orders_Quantity ON dbo.Orders(Quantity);
            GO
            CREATE PROCEDURE dbo.Find AS SELECT o.OrderId FROM dbo.Orders o {tail};
            """;

        var findings = ScanSqlWithCatalog(sql);

        Assert.Equal(expected, findings.Count(finding => finding.Kind == SargabilityFindingKind.FunctionWrappedColumn));
    }

    [Theory]
    [InlineData("CAST(A AS BIGINT)", "CONVERT(BIGINT, A) = 5", false)]
    [InlineData("CONVERT(BIGINT, A)", "CAST(A AS BIGINT) = 5", false)]
    [InlineData("CONVERT(BIGINT, A, 0)", "CAST(A AS BIGINT) = 5", false)]
    [InlineData("CAST(A AS BIGINT)", "CONVERT(BIGINT, A, 0) = 5", false)]
    [InlineData("IIF(A > 1, A, 0)", "CASE WHEN A > 1 THEN A ELSE 0 END = 5", false)]
    [InlineData("CASE WHEN A > 1 THEN A ELSE 0 END", "IIF(A > 1, A, 0) = 5", false)]
    [InlineData("IIF(A > 1, A, 0)", "IIF(A > 1, A, 0) = 5", false)]
    [InlineData("CASE A WHEN 1 THEN 10 ELSE A END", "CASE WHEN A = 1 THEN 10 ELSE A END = 5", false)]
    [InlineData("CASE WHEN A = 1 THEN 10 END", "CASE A WHEN 1 THEN 10 ELSE NULL END = 5", false)]
    [InlineData("COALESCE(B, 0)", "COALESCE(B, 0) = 5", false)]
    [InlineData("NULLIF(B, 0)", "NULLIF(B, 0) = 5", false)]
    [InlineData("-A", "-A = -5", false)]
    [InlineData("A * 1.5", "A * 1.5 = 7.5", false)]
    [InlineData("CASE WHEN A > 1 AND B < 5 THEN A ELSE -A END", "IIF(A > 1 AND B < 5, A, -A) = -7", false)]
    [InlineData("CASE WHEN B IS NULL THEN 0 ELSE B END", "IIF(B IS NULL, 0, B) = 5", false)]
    [InlineData("IIF(A <> 1, A, 9)", "IIF(A != 1, A, 9) = 5", false)]
    [InlineData("IIF(A > 1, A, 0)", "IIF(A >= 1, A, 0) = 5", true)]
    [InlineData("IIF(A > 1, A, 0)", "IIF(1 < A, A, 0) = 5", true)]
    [InlineData("IIF(A > 1, A, 0)", "IIF(A > 1, A, 1) = 5", true)]
    [InlineData("CASE WHEN A = 1 THEN 10 WHEN A = 2 THEN 20 END", "CASE WHEN A = 2 THEN 20 WHEN A = 1 THEN 10 END = 5", true)]
    [InlineData("COALESCE(B, 0)", "COALESCE(B, 1) = 5", true)]
    [InlineData("A * 1.5", "A * 1.50 = 7.5", true)]
    [InlineData("A * 1.5", "1.5 * A = 7.5", true)]
    [InlineData("-A", "0 - A = -5", true)]
    [InlineData("A + 1", "1 + A = 5", true)]
    public void IndexedComputedColumnWithTheSameExpressionTree_SuppressesTheWrapperFindingOnlyWhenTheEngineMatchesIt(string definition, string predicate, bool fires)
    {
        var sql = $"""
            CREATE TABLE dbo.Orders (OrderId INT NOT NULL PRIMARY KEY, A INT NOT NULL, B INT NULL, Calc AS {definition});
            GO
            CREATE INDEX IX_Orders_A ON dbo.Orders(A);
            CREATE INDEX IX_Orders_B ON dbo.Orders(B);
            CREATE INDEX IX_Orders_Calc ON dbo.Orders(Calc);
            GO
            CREATE PROCEDURE dbo.Find AS SELECT OrderId FROM dbo.Orders WHERE {predicate};
            """;

        Assert.Equal(fires, ScanSqlWithCatalog(sql).Count > 0);
    }

    [Fact]
    public void ConvertOnColumn_NoOpConvertToSameCategory_DoesNotFire()
    {
        var sql = """
            CREATE TABLE dbo.Orders (OrderId INT NOT NULL PRIMARY KEY, Quantity INT NOT NULL);
            GO
            CREATE INDEX IX_Orders_Quantity ON dbo.Orders(Quantity);
            GO
            SELECT OrderId FROM dbo.Orders WHERE CONVERT(INT, Quantity) = 5;
            """;
        var findings = ScanSqlWithCatalog(sql);

        Assert.Empty(findings);
    }

    [Fact]
    public void CastOnColumn_IdenticalStringType_StillFires()
    {
        var sql = """
            CREATE TABLE dbo.Orders (OrderId INT NOT NULL PRIMARY KEY, Code VARCHAR(20) NOT NULL);
            GO
            CREATE INDEX IX_Orders_Code ON dbo.Orders(Code);
            GO
            SELECT OrderId FROM dbo.Orders WHERE CAST(Code AS VARCHAR(20)) = 'C10';
            """;
        var findings = ScanSqlWithCatalog(sql);

        var finding = Assert.Single(findings);
        Assert.Equal(SargabilityFindingKind.CastOrConvertOnColumn, finding.Kind);
        Assert.Equal("Code", finding.ColumnName);
    }

    [Fact]
    public void ConvertOnColumn_IdenticalBinaryType_StillFires()
    {
        var sql = """
            CREATE TABLE dbo.Orders (OrderId INT NOT NULL PRIMARY KEY, Tag VARBINARY(16) NOT NULL);
            GO
            CREATE INDEX IX_Orders_Tag ON dbo.Orders(Tag);
            GO
            SELECT OrderId FROM dbo.Orders WHERE CONVERT(VARBINARY(16), Tag) = 0x01;
            """;
        var findings = ScanSqlWithCatalog(sql);

        var finding = Assert.Single(findings);
        Assert.Equal(SargabilityFindingKind.CastOrConvertOnColumn, finding.Kind);
        Assert.Equal("Tag", finding.ColumnName);
    }

    [Fact]
    public void CastOnColumn_CastToWiderNumericCategory_DoesNotFire()
    {
        var sql = """
            CREATE TABLE dbo.Orders (OrderId INT NOT NULL PRIMARY KEY, Quantity INT NOT NULL);
            GO
            CREATE INDEX IX_Orders_Quantity ON dbo.Orders(Quantity);
            GO
            SELECT OrderId FROM dbo.Orders WHERE CAST(Quantity AS BIGINT) = 5;
            """;
        var findings = ScanSqlWithCatalog(sql);

        Assert.Empty(findings);
    }

    [Fact]
    public void CastOnColumn_NarrowingDecimalCast_DoesNotFire()
    {
        var sql = """
            CREATE TABLE dbo.Orders (OrderId INT NOT NULL PRIMARY KEY, Amount DECIMAL(18,4) NOT NULL);
            GO
            CREATE INDEX IX_Orders_Amount ON dbo.Orders(Amount);
            GO
            SELECT OrderId FROM dbo.Orders WHERE CAST(Amount AS DECIMAL(5,0)) = 5;
            """;
        var findings = ScanSqlWithCatalog(sql);

        Assert.Empty(findings);
    }

    [Fact]
    public void CastOnColumn_DateTime2TruncatedToDate_DoesNotFire()
    {
        var sql = """
            CREATE TABLE dbo.Orders (OrderId INT NOT NULL PRIMARY KEY, CreatedAt DATETIME2(3) NOT NULL);
            GO
            CREATE INDEX IX_Orders_CreatedAt ON dbo.Orders(CreatedAt);
            GO
            SELECT OrderId FROM dbo.Orders WHERE CAST(CreatedAt AS DATE) = '2021-01-01';
            """;
        var findings = ScanSqlWithCatalog(sql);

        Assert.Empty(findings);
    }

    [Fact]
    public void CastOnColumn_DateTimeTruncatedToTime_Fires()
    {
        var sql = """
            CREATE TABLE dbo.Orders (OrderId INT NOT NULL PRIMARY KEY, CreatedAt DATETIME2(3) NOT NULL);
            GO
            CREATE INDEX IX_Orders_CreatedAt ON dbo.Orders(CreatedAt);
            GO
            SELECT OrderId FROM dbo.Orders WHERE CAST(CreatedAt AS TIME) = '01:00';
            """;
        var findings = ScanSqlWithCatalog(sql);

        var finding = Assert.Single(findings);
        Assert.Equal(SargabilityFindingKind.CastOrConvertOnColumn, finding.Kind);
        Assert.Equal("CreatedAt", finding.ColumnName);
    }

    [Theory]
    [InlineData("DATETIME", true)]
    [InlineData("DATETIME2(3)", true)]
    [InlineData("SMALLDATETIME", true)]
    [InlineData("TIME(0)", false)]
    public void CastOnTimeColumn_ToADateAndTimeType_HasNoSeekRangeThroughTheConversion(string target, bool fires)
    {
        var sql = $"""
            CREATE TABLE dbo.Orders (OrderId INT NOT NULL PRIMARY KEY, StartsAt TIME(7) NOT NULL);
            GO
            CREATE INDEX IX_Orders_StartsAt ON dbo.Orders(StartsAt);
            GO
            SELECT OrderId FROM dbo.Orders WHERE CAST(StartsAt AS {target}) = '01:00';
            """;

        Assert.Equal(fires, ScanSqlWithCatalog(sql).Count == 1);
    }

    [Fact]
    public void CastOnColumn_DateTimeOffsetCastAwayFromOffset_StillFires()
    {
        var sql = """
            CREATE TABLE dbo.Orders (OrderId INT NOT NULL PRIMARY KEY, CreatedAt DATETIMEOFFSET(3) NOT NULL);
            GO
            CREATE INDEX IX_Orders_CreatedAt ON dbo.Orders(CreatedAt);
            GO
            SELECT OrderId FROM dbo.Orders WHERE CAST(CreatedAt AS DATETIME2) = '2021-01-01';
            """;
        var findings = ScanSqlWithCatalog(sql);

        var finding = Assert.Single(findings);
        Assert.Equal(SargabilityFindingKind.CastOrConvertOnColumn, finding.Kind);
        Assert.Equal("CreatedAt", finding.ColumnName);
    }

    [Fact]
    public void CastOnColumn_NumericCastToVarchar_StillFires()
    {
        var sql = """
            CREATE TABLE dbo.Orders (OrderId INT NOT NULL PRIMARY KEY, Quantity INT NOT NULL);
            GO
            CREATE INDEX IX_Orders_Quantity ON dbo.Orders(Quantity);
            GO
            SELECT OrderId FROM dbo.Orders WHERE CAST(Quantity AS VARCHAR(20)) = '5';
            """;
        var findings = ScanSqlWithCatalog(sql);

        var finding = Assert.Single(findings);
        Assert.Equal(SargabilityFindingKind.CastOrConvertOnColumn, finding.Kind);
        Assert.Equal("Quantity", finding.ColumnName);
    }

    [Fact]
    public void CastOnColumn_NoOpCastOnArithmeticExpression_StillFires()
    {
        var sql = """
            CREATE TABLE dbo.Orders (OrderId INT NOT NULL PRIMARY KEY, Quantity INT NOT NULL);
            GO
            CREATE INDEX IX_Orders_Quantity ON dbo.Orders(Quantity);
            GO
            SELECT OrderId FROM dbo.Orders WHERE CAST(Quantity + 1 AS INT) = 5;
            """;
        var findings = ScanSql(sql);

        var finding = Assert.Single(findings);
        Assert.Equal(SargabilityFindingKind.CastOrConvertOnColumn, finding.Kind);
        Assert.Equal("Quantity", finding.ColumnName);
    }

    [Fact]
    public void FunctionWrappedColumn_CoalesceOnColumn_Fires()
    {
        var findings = ScanFixture("FUNCTION_WRAPPED_COLUMN_coalesce_fires.sql");

        var finding = Assert.Single(findings);
        Assert.Equal(SargabilityFindingKind.FunctionWrappedColumn, finding.Kind);
        Assert.Equal("ClosedDate", finding.ColumnName);
        Assert.Equal("COALESCE", finding.Detail);
    }

    [Fact]
    public void FunctionWrappedColumn_CoalesceSargableRewrite_DoesNotFire()
    {
        var findings = ScanFixture("FUNCTION_WRAPPED_COLUMN_coalesce_clean.sql");

        Assert.Empty(findings);
    }

    [Fact]
    public void FunctionWrappedColumn_CaseWhenTestWrapsColumn_Fires()
    {

        var findings = ScanFixture("FUNCTION_WRAPPED_COLUMN_case_when_test_fires.sql");

        var finding = Assert.Single(findings);
        Assert.Equal(SargabilityFindingKind.FunctionWrappedColumn, finding.Kind);
        Assert.Equal("MobileNumber", finding.ColumnName);
        Assert.Equal("CASE", finding.Detail);
    }

    [Fact]
    public void FunctionWrappedColumn_CaseWhenTestSargableRewrite_DoesNotFire()
    {
        var findings = ScanFixture("FUNCTION_WRAPPED_COLUMN_case_when_test_clean.sql");

        Assert.Empty(findings);
    }

    [Fact]
    public void FunctionWrappedColumn_CaseThenValueWrapsColumn_Fires()
    {
        var findings = ScanFixture("FUNCTION_WRAPPED_COLUMN_case_then_value_fires.sql");

        var finding = Assert.Single(findings);
        Assert.Equal(SargabilityFindingKind.FunctionWrappedColumn, finding.Kind);
        Assert.Equal("DomesticStatus", finding.ColumnName);
        Assert.Equal("CASE", finding.Detail);
    }

    [Fact]
    public void FunctionWrappedColumn_CaseThenValueSargableRewrite_DoesNotFire()
    {
        var findings = ScanFixture("FUNCTION_WRAPPED_COLUMN_case_then_value_clean.sql");

        Assert.Empty(findings);
    }

    [Fact]
    public void FunctionWrappedColumn_NullIfOnColumn_Fires()
    {
        var findings = ScanFixture("FUNCTION_WRAPPED_COLUMN_nullif_fires.sql");

        var finding = Assert.Single(findings);
        Assert.Equal(SargabilityFindingKind.FunctionWrappedColumn, finding.Kind);
        Assert.Equal("Region", finding.ColumnName);
        Assert.Equal("NULLIF", finding.Detail);
    }

    [Fact]
    public void FunctionWrappedColumn_NullIfSargableRewrite_DoesNotFire()
    {
        var findings = ScanFixture("FUNCTION_WRAPPED_COLUMN_nullif_clean.sql");

        Assert.Empty(findings);
    }

    [Fact]
    public void FunctionWrappedColumn_IifPredicateWrapsColumn_Fires()
    {
        var findings = ScanFixture("FUNCTION_WRAPPED_COLUMN_iif_fires.sql");

        var finding = Assert.Single(findings);
        Assert.Equal(SargabilityFindingKind.FunctionWrappedColumn, finding.Kind);
        Assert.Equal("MobileNumber", finding.ColumnName);
        Assert.Equal("IIF", finding.Detail);
    }

    [Fact]
    public void FunctionWrappedColumn_IifSargableRewrite_DoesNotFire()
    {
        var findings = ScanFixture("FUNCTION_WRAPPED_COLUMN_iif_clean.sql");

        Assert.Empty(findings);
    }

    [Fact]
    public void CastOnColumn_CastOnLiteralBounds_DoesNotFire()
    {
        var findings = ScanFixture("CAST_CONVERT_ON_COLUMN_clean.sql");

        Assert.Empty(findings);
    }

    [Fact]
    public void FunctionWrappedColumn_JsonValueNoComputedColumn_Fires()
    {
        var findings = ScanFixture("FUNCTION_WRAPPED_COLUMN_json_value_fires.sql");

        var finding = Assert.Single(findings);
        Assert.Equal(SargabilityFindingKind.FunctionWrappedColumn, finding.Kind);
        Assert.Equal("Payload", finding.ColumnName);
        Assert.Equal("JSON_VALUE", finding.Detail);
    }

    [Fact]
    public void CaseFoldOnColumn_UpperWrapsColumn_Fires()
    {
        var findings = ScanFixture("CASE_FOLD_ON_COLUMN_fires.sql");

        var finding = Assert.Single(findings);
        Assert.Equal(SargabilityFindingKind.CaseFoldOnColumn, finding.Kind);
        Assert.Equal("Email", finding.ColumnName);
        Assert.Contains("collation unresolved", finding.Detail);
    }

    [Fact]
    public void DateFunctionOnColumn_YearOnColumn_Fires()
    {
        var findings = ScanFixture("DATE_YEAR_ON_COLUMN_fires.sql");

        var finding = Assert.Single(findings);
        Assert.Equal(SargabilityFindingKind.DateFunctionOnColumn, finding.Kind);
        Assert.Equal("OrderDate", finding.ColumnName);
        Assert.Equal("YEAR", finding.Detail);
    }

    [Fact]
    public void DateFunctionOnColumn_DateDiffOnColumn_Fires()
    {
        var findings = ScanFixture("DATE_DATEDIFF_ON_COLUMN_fires.sql");

        var finding = Assert.Single(findings);
        Assert.Equal(SargabilityFindingKind.DateFunctionOnColumn, finding.Kind);
        Assert.Equal("LastActiveAt", finding.ColumnName);
        Assert.Equal("DATEDIFF", finding.Detail);
    }

    [Fact]
    public void CharindexOrLeftOnColumn_CharindexPrefixMatch_FiresWithRewriteAdvice()
    {
        var findings = ScanFixture("CHARINDEX_PREFIX_MATCH_fires.sql");

        var finding = Assert.Single(findings);
        Assert.Equal(SargabilityFindingKind.CharindexOrLeftOnColumn, finding.Kind);
        Assert.Equal("Code", finding.ColumnName);
        Assert.Contains("rewritable to col LIKE", finding.Detail);
    }

    [Fact]
    public void CharindexOrLeftOnColumn_CharindexSubstringSearch_FiresWithNoRewriteAdvice()
    {
        var findings = ScanFixture("CHARINDEX_SUBSTRING_fires.sql");

        var finding = Assert.Single(findings);
        Assert.Equal(SargabilityFindingKind.CharindexOrLeftOnColumn, finding.Kind);
        Assert.Equal("Code", finding.ColumnName);
        Assert.Contains("no sargable rewrite exists", finding.Detail);
    }

    [Fact]
    public void CharindexOrLeftOnColumn_LeftPrefixMatch_FiresWithRewriteAdvice()
    {
        var findings = ScanFixture("LEFT_PREFIX_MATCH_fires.sql");

        var finding = Assert.Single(findings);
        Assert.Equal(SargabilityFindingKind.CharindexOrLeftOnColumn, finding.Kind);
        Assert.Equal("Sku", finding.ColumnName);
        Assert.Contains("rewritable to col LIKE", finding.Detail);
    }

    [Fact]
    public void LeadingWildcardLike_PercentPrefix_Fires()
    {
        var findings = ScanFixture("LEADING_WILDCARD_LIKE_fires.sql");

        var finding = Assert.Single(findings);
        Assert.Equal(SargabilityFindingKind.LeadingWildcardLike, finding.Kind);
        Assert.Equal("DisplayName", finding.ColumnName);
    }

    private static IReadOnlyList<SargabilityFinding> ScanStringCast(string collation, string castTarget) =>
        ScanSqlWithCatalog(
            $"CREATE TABLE dbo.Names (Id INT NOT NULL PRIMARY KEY, Code VARCHAR(20) COLLATE {collation} NOT NULL);"
            + "CREATE INDEX IX_Names_Code ON dbo.Names(Code);"
            + "\nGO\n"
            + $"CREATE PROCEDURE dbo.usp_Get @p NVARCHAR(20) AS SELECT Id FROM dbo.Names WHERE CAST(Code AS {castTarget}) = @p;");

    [Theory]
    [InlineData("Latin1_General_CI_AS", "NVARCHAR(20)")]
    [InlineData("Latin1_General_CI_AS", "NVARCHAR(100)")]
    public void CastOfAWindowsCollationVarcharToAnAtLeastAsWideNvarchar_NeverFires(string collation, string castTarget)
    {
        Assert.Empty(ScanStringCast(collation, castTarget));
    }

    [Theory]
    [InlineData("SQL_Latin1_General_CP1_CI_AS", "NVARCHAR(20)")]
    [InlineData("Latin1_General_CI_AS", "NVARCHAR(3)")]
    [InlineData("Latin1_General_CI_AS", "VARCHAR(100)")]
    public void OtherStringCastsOnAColumn_StillFire(string collation, string castTarget)
    {
        Assert.Single(ScanStringCast(collation, castTarget));
    }

    [Fact]
    public void LikeOfJustAPercent_NeverFiresLeadingWildcard()
    {
        Assert.Empty(ScanSql("SELECT Id FROM dbo.Names WHERE Code LIKE '%';"));
    }

    [Theory]
    [InlineData("%a")]
    [InlineData("%%")]
    [InlineData("_")]
    public void LikeStartingWithAWildcardAndMore_StillFiresLeadingWildcard(string pattern)
    {
        Assert.Single(ScanSql($"SELECT Id FROM dbo.Names WHERE Code LIKE '{pattern}';"));
    }

    [Theory]
    [InlineData("[ab", "")]
    [InlineData("[a-c", "")]
    [InlineData("[a", "")]
    [InlineData("[", "")]
    [InlineData("[^a]%", "")]
    [InlineData("[^a]%", " ESCAPE '\\'")]
    [InlineData("[ab", " ESCAPE '\\'")]
    [InlineData("%a", " ESCAPE '^'")]
    [InlineData("[a!]", " ESCAPE '!'")]
    public void LikeWhoseLeadingTextGivesTheEngineNoPrefix_FiresLeadingWildcard(string pattern, string escape)
    {
        var finding = Assert.Single(ScanSql($"SELECT Id FROM dbo.Names WHERE Code LIKE '{pattern}'{escape};"));

        Assert.Equal(SargabilityFindingKind.LeadingWildcardLike, finding.Kind);
    }

    [Theory]
    [InlineData("x[ab", "")]
    [InlineData("xy[", "")]
    [InlineData("[ab]%", "")]
    [InlineData("[a-c]%", "")]
    [InlineData("[a]", "")]
    [InlineData("[a]%", "")]
    [InlineData("[^]", "")]
    [InlineData("\\[ab", " ESCAPE '\\'")]
    [InlineData("\\\\[ab", " ESCAPE '\\'")]
    [InlineData("\\%a", " ESCAPE '\\'")]
    [InlineData("\\\\%a", " ESCAPE '\\'")]
    [InlineData("%", " ESCAPE '\\'")]
    [InlineData("%a", " ESCAPE '%'")]
    [InlineData("[-a]%", "")]
    public void LikeWhoseLeadingTextGivesTheEngineAPrefixOrCannotBeDecided_DoesNotFireLeadingWildcard(string pattern, string escape)
    {
        Assert.Empty(ScanSql($"SELECT Id FROM dbo.Names WHERE Code LIKE '{pattern}'{escape};"));
    }

    [Theory]
    [InlineData("'[^' + @p")]
    [InlineData("'[a' + @p")]
    [InlineData("'x' + @p")]
    [InlineData("@p")]
    public void LikeWhoseConcatenatedTailCouldCompleteTheSet_DoesNotFireLeadingWildcard(string pattern)
    {
        Assert.Empty(ScanSql($"CREATE PROCEDURE dbo.usp_P @p VARCHAR(20) AS SELECT Id FROM dbo.Names WHERE Code LIKE {pattern};"));
    }

    [Theory]
    [InlineData("'[^a' + @p")]
    [InlineData("'_' + @p")]
    [InlineData("'%' + @p")]
    public void LikeWhoseConcatenatedHeadAlreadyEndsThePrefix_FiresLeadingWildcard(string pattern)
    {
        Assert.Single(ScanSql($"CREATE PROCEDURE dbo.usp_P @p VARCHAR(20) AS SELECT Id FROM dbo.Names WHERE Code LIKE {pattern};"));
    }

    [Theory]
    [InlineData("^a[[bc]")]
    [InlineData("^[[ab]c")]
    public void RegexpLikePattern_NestedBracket_FiresAsNoLiteralPrefix(string pattern)
    {
        var finding = Assert.Single(ScanSql(RegexpQuery(pattern)));

        Assert.Equal(SargabilityFindingKind.RegexpPatternNoLiteralPrefix, finding.Kind);
    }

    [Theory]
    [InlineData("^a{6}")]
    [InlineData("^ab{6}")]
    [InlineData("^a{9}")]
    [InlineData("^ab{8}")]
    [InlineData("^a{100}")]
    [InlineData("^a{3000000000}")]
    [InlineData("^a{2,100}")]
    [InlineData("^a[[]")]
    [InlineData("^a[[")]
    public void RegexpLikePattern_RepeatCountOfAnySizeOrBracketWithoutNesting_DoesNotFire(string pattern)
    {
        Assert.Empty(ScanSql(RegexpQuery(pattern)));
    }

    [Fact]
    public void LeadingWildcardLike_TrailingWildcardOnly_DoesNotFire()
    {
        var findings = ScanFixture("LEADING_WILDCARD_LIKE_clean.sql");

        Assert.Empty(findings);
    }

    [Fact]
    public void LeadingWildcardLike_LeadingSingleCharWildcard_Fires()
    {
        var sql = """
            CREATE TABLE dbo.Users (UserId INT NOT NULL PRIMARY KEY, DisplayName NVARCHAR(40) NOT NULL);
            GO
            CREATE INDEX IX_Users_DisplayName ON dbo.Users(DisplayName);
            GO
            SELECT UserId FROM dbo.Users WHERE DisplayName LIKE '_ozar';
            """;
        var findings = ScanSql(sql);

        var finding = Assert.Single(findings);
        Assert.Equal(SargabilityFindingKind.LeadingWildcardLike, finding.Kind);
        Assert.Equal("DisplayName", finding.ColumnName);
    }

    [Fact]
    public void LeadingWildcardLike_LeadingCharacterClass_DoesNotFire()
    {
        var sql = """
            CREATE TABLE dbo.Users (UserId INT NOT NULL PRIMARY KEY, DisplayName NVARCHAR(40) NOT NULL);
            GO
            CREATE INDEX IX_Users_DisplayName ON dbo.Users(DisplayName);
            GO
            SELECT UserId FROM dbo.Users WHERE DisplayName LIKE '[ab]ozar';
            """;
        var findings = ScanSql(sql);

        Assert.Empty(findings);
    }

    [Fact]
    public void LeadingWildcardLike_LeadingNegatedCharacterClass_Fires()
    {
        var sql = """
            CREATE TABLE dbo.Users (UserId INT NOT NULL PRIMARY KEY, DisplayName NVARCHAR(40) NOT NULL);
            GO
            CREATE INDEX IX_Users_DisplayName ON dbo.Users(DisplayName);
            GO
            SELECT UserId FROM dbo.Users WHERE DisplayName LIKE '[^ab]ozar';
            """;
        var findings = ScanSql(sql);

        var finding = Assert.Single(findings);
        Assert.Equal(SargabilityFindingKind.LeadingWildcardLike, finding.Kind);
        Assert.Equal("DisplayName", finding.ColumnName);
    }

    [Fact]
    public void LeadingWildcardLike_PatternHasEscapeClauseButStartsWithUnescapedWildcard_Fires()
    {
        var sql = """
            CREATE TABLE dbo.Users (UserId INT NOT NULL PRIMARY KEY, DisplayName NVARCHAR(40) NOT NULL);
            GO
            CREATE INDEX IX_Users_DisplayName ON dbo.Users(DisplayName);
            GO
            SELECT UserId FROM dbo.Users WHERE DisplayName LIKE '_ozar' ESCAPE '$';
            """;
        var findings = ScanSql(sql);

        Assert.Single(findings);
    }

    [Fact]
    public void LeadingWildcardLike_PatternStartsWithEscapedWildcard_DoesNotFire()
    {
        var sql = """
            CREATE TABLE dbo.Users (UserId INT NOT NULL PRIMARY KEY, DisplayName NVARCHAR(40) NOT NULL);
            GO
            CREATE INDEX IX_Users_DisplayName ON dbo.Users(DisplayName);
            GO
            SELECT UserId FROM dbo.Users WHERE DisplayName LIKE '$_ozar%' ESCAPE '$';
            """;
        var findings = ScanSql(sql);

        Assert.Empty(findings);
    }

    [Fact]
    public void ColumnArithmetic_AddOnColumn_Fires()
    {
        var findings = ScanFixture("COLUMN_ARITHMETIC_fires.sql");

        var finding = Assert.Single(findings);
        Assert.Equal(SargabilityFindingKind.ColumnArithmetic, finding.Kind);
        Assert.Equal("UnitPrice", finding.ColumnName);
        Assert.Equal("Add", finding.Detail);
    }

    [Fact]
    public void ColumnArithmetic_ArithmeticMovedToLiteralSide_DoesNotFire()
    {
        var findings = ScanFixture("COLUMN_ARITHMETIC_clean.sql");

        Assert.Empty(findings);
    }

    [Fact]
    public void ColumnArithmetic_ReversedOperandOrder_StillFires()
    {
        var sql = """
            CREATE TABLE dbo.Products (ProductId INT NOT NULL PRIMARY KEY, UnitPrice DECIMAL(10,2) NOT NULL);
            GO
            CREATE INDEX IX_Products_UnitPrice ON dbo.Products(UnitPrice);
            GO
            SELECT ProductId FROM dbo.Products WHERE 3.975 > UnitPrice + 1;
            """;
        var result = SqlScriptParser.ParseText("test.sql", sql);
        Assert.False(result.HasErrors, string.Join("; ", result.Errors.Select(e => e.Message)));

        var findings = NonSargablePredicateScanner.Scan(result);

        var finding = Assert.Single(findings);
        Assert.Equal(SargabilityFindingKind.ColumnArithmetic, finding.Kind);
        Assert.Equal("UnitPrice", finding.ColumnName);
    }

    [Fact]
    public void LikePattern_Parameterized_DoesNotFire()
    {
        var findings = ScanFixture("LIKE_PATTERN_PARAMETERIZED_clean.sql");

        Assert.Empty(findings);
    }

    [Fact]
    public void LikePattern_LiteralWithoutLeadingWildcard_DoesNotFire()
    {
        var findings = ScanFixture("LIKE_PATTERN_LITERAL_NO_WILDCARD_clean.sql");

        Assert.Empty(findings);
    }

    [Fact]
    public void RegexpLikePattern_Parameterized_DoesNotFire()
    {
        var findings = ScanFixture("REGEXP_PATTERN_PARAMETERIZED_clean.sql");

        Assert.Empty(findings);
    }

    [Fact]
    public void RegexpLikePattern_AnchoredLiteral_DoesNotFire()
    {
        var findings = ScanFixture("REGEXP_PATTERN_NO_LITERAL_PREFIX_clean.sql");

        Assert.Empty(findings);
    }

    [Fact]
    public void RegexpLikePattern_LiteralWithoutAnchoredPrefix_FiresAsNoLiteralPrefix()
    {
        var findings = ScanFixture("REGEXP_PATTERN_NO_LITERAL_PREFIX_fires.sql");

        var finding = Assert.Single(findings);
        Assert.Equal(SargabilityFindingKind.RegexpPatternNoLiteralPrefix, finding.Kind);
        Assert.Equal("DisplayName", finding.ColumnName);
    }

    [Theory]
    [InlineData("^[a-c]")]
    [InlineData("^ab?")]
    [InlineData("^ab*")]
    [InlineData("^ab+")]
    [InlineData("^a{2,3}")]
    [InlineData("^a[bc]d")]
    [InlineData(@"^abc\.")]
    [InlineData(@"^[\d]")]
    [InlineData("^abc[^x]")]
    [InlineData("^ab[^x]c")]
    [InlineData("^a[^x]")]
    [InlineData("^abc[[]")]
    [InlineData(@"^\e12")]
    [InlineData(@"^\g12")]
    [InlineData(@"^\y12")]
    [InlineData("^[[]bc")]
    public void RegexpLikePattern_AnchoredClassOrQuantifiedLiteral_DoesNotFire(string pattern)
    {
        var findings = ScanSql(RegexpQuery(pattern));

        Assert.Empty(findings);
    }

    [Theory]
    [InlineData("abc")]
    [InlineData("^abc.*")]
    [InlineData("^a.c")]
    [InlineData("^(abc)")]
    [InlineData("^a|^b")]
    [InlineData("^abc$")]
    [InlineData(@"^\d")]
    [InlineData("^a?b")]
    [InlineData("^a*")]
    [InlineData("^[^a]")]
    [InlineData("^[^x]bc")]
    [InlineData(@"^\t12")]
    [InlineData(@"^\w12")]
    [InlineData(@"^\Qab\E")]
    [InlineData("^ab[[:alpha:]]")]
    [InlineData("^a[b]c|cd")]
    [InlineData("^[b]?|cd")]
    [InlineData("^[b]?")]
    [InlineData("^[b]$")]
    public void RegexpLikePattern_NoSeekableLeadingRun_Fires(string pattern)
    {
        var findings = ScanSql(RegexpQuery(pattern));

        var finding = Assert.Single(findings);
        Assert.Equal(SargabilityFindingKind.RegexpPatternNoLiteralPrefix, finding.Kind);
    }

    [Fact]
    public void RegexpLikeOnWrappedColumn_WithAnchoredLiteralPrefix_FiresCaseFold()
    {
        var sql = RegexpFlagQuery("^ABC", string.Empty, "Latin1_General_100_CI_AS")
            .Replace("REGEXP_LIKE(DisplayName,", "REGEXP_LIKE(UPPER(DisplayName),", StringComparison.Ordinal);

        var finding = Assert.Single(ScanSqlWithCatalog(sql));

        Assert.Equal(SargabilityFindingKind.CaseFoldOnColumn, finding.Kind);
        Assert.Equal("DisplayName", finding.ColumnName);
    }

    [Theory]
    [InlineData("^abc", "m", "Latin1_General_100_CI_AS")]
    [InlineData("^abc", "im", "Latin1_General_100_CI_AS")]
    [InlineData("^12", "m", "Latin1_General_100_BIN2")]
    [InlineData("^abc", "i", "Latin1_General_100_BIN2")]
    [InlineData("^abc", "ci", "Latin1_General_BIN")]
    [InlineData("^12a", "i", "Latin1_General_100_BIN2")]
    [InlineData("^ab+", "i", "Latin1_General_100_BIN2")]
    public void RegexpLikeFlags_TheSeekRangeIgnores_FireAsDroppedMatches(string pattern, string flags, string collation)
    {
        var finding = Assert.Single(ScanSqlWithCatalog(RegexpFlagQuery(pattern, flags, collation)));

        Assert.Equal(SargabilityFindingKind.RegexpSeekDropsMatches, finding.Kind);
        Assert.Equal("DisplayName", finding.ColumnName);
    }

    [Theory]
    [InlineData("^abc", "i", "Latin1_General_100_CI_AS")]
    [InlineData("^abc", "i", "Latin1_General_100_CS_AS")]
    [InlineData("^abc", "c", "Latin1_General_100_BIN2")]
    [InlineData("^abc", "ic", "Latin1_General_100_BIN2")]
    [InlineData("^abc", "s", "Latin1_General_100_BIN2")]
    [InlineData("^abc", "cs", "Latin1_General_100_CI_AS")]
    [InlineData("^12", "i", "Latin1_General_100_BIN2")]
    [InlineData("^1a?", "i", "Latin1_General_100_BIN2")]
    [InlineData("^12[ab]", "i", "Latin1_General_100_BIN2")]
    public void RegexpLikeFlags_TheSeekRangeHonoursOrCannotMiss_DoNotFire(string pattern, string flags, string collation) =>
        Assert.Empty(ScanSqlWithCatalog(RegexpFlagQuery(pattern, flags, collation)));

    [Theory]
    [InlineData("WHERE NOT REGEXP_LIKE(DisplayName, '^abc', 'm')")]
    [InlineData("WHERE CASE WHEN REGEXP_LIKE(DisplayName, '^abc', 'm') THEN 1 ELSE 0 END = 1")]
    [InlineData("WHERE UserId = 1 AND REGEXP_LIKE(DisplayName, '^abc', 'm')")]
    public void RegexpLikeFlags_WhereNoSeekOnTheColumnCanHappen_DoNotFire(string where) =>
        Assert.Empty(ScanSqlWithCatalog(RegexpFlagQuery("^abc", "m", "Latin1_General_100_CI_AS")
            .Replace("WHERE REGEXP_LIKE(DisplayName, '^abc', 'm')", where, StringComparison.Ordinal)));

    [Fact]
    public void RegexpLikeFlags_OnAnUnindexedColumn_DoNotFire() =>
        Assert.Empty(ScanSqlWithCatalog(RegexpFlagQuery("^abc", "m", "Latin1_General_100_CI_AS")
            .Replace("CREATE INDEX IX_Users_DisplayName ON dbo.Users(DisplayName);", string.Empty, StringComparison.Ordinal)));

    private static string RegexpFlagQuery(string pattern, string flags, string collation) =>
        RegexpQuery(pattern)
            .Replace("DisplayName NVARCHAR(40) NOT NULL", $"DisplayName VARCHAR(40) COLLATE {collation} NOT NULL", StringComparison.Ordinal)
            .Replace($"'{pattern}')", $"'{pattern}', '{flags}')", StringComparison.Ordinal);

    [Fact]
    public void RegexpLikeFlags_FromAVariable_NeverFires()
    {
        var findings = ScanSql(RegexpQuery("^abc").Replace("'^abc')", "'^abc', @flags)", StringComparison.Ordinal).Replace("SELECT UserId", "DECLARE @flags VARCHAR(10) = 'i'; SELECT UserId", StringComparison.Ordinal));

        Assert.Empty(findings);
    }

    [Theory]
    [InlineData("^ab+|cd", "", "alternation")]
    [InlineData("^ab*|cd", "", "alternation")]
    [InlineData("^ab?|cd", "", "alternation")]
    [InlineData("^a{2}|cd", "", "alternation")]
    [InlineData("^ab+|cd|ef", "", "alternation")]
    [InlineData("^ab+|^cd", "", "alternation")]
    [InlineData("^ab+|c", "", "alternation")]
    [InlineData("^ab+|^a", "", "alternation")]
    [InlineData("^ab+|^c$", "", "alternation")]
    [InlineData("^ab+(c)|d", "", "alternation")]
    [InlineData("^[ab]?$|x", "", "alternation")]
    [InlineData("^[ab]+c|cd", "", "alternation")]
    [InlineData("^ab+|cd", ", 'c'", "alternation")]
    [InlineData("^ab+|cd", ", 's'", "alternation")]
    [InlineData("^ab+|cd", ", 'ic'", "alternation")]
    [InlineData("^ab+|cd", ", 'm'", "m")]
    [InlineData("^[ab]?c", "", "optional-class")]
    [InlineData("^[a-c]?d", "", "optional-class")]
    [InlineData("^[ab]*c", "", "optional-class")]
    [InlineData("^[ab]{0,2}c", "", "optional-class")]
    [InlineData("^[ab]??c", "", "optional-class")]
    [InlineData("^a[ab]?", "", "optional-class")]
    [InlineData("^a[ab]*$", "", "optional-class")]
    [InlineData("^[12]?3", "", "optional-class")]
    [InlineData("^a[b]{2}", "", "counted-class")]
    [InlineData("^ab[c]{3}", "", "counted-class")]
    [InlineData("^a[b]{2,}", "", "counted-class")]
    [InlineData("^a[b]{2,4}c", "", "counted-class")]
    [InlineData("^[b]{2}", "", "counted-class")]
    [InlineData("^ab+|ab", "", "alternation")]
    [InlineData("^a[b]+|cd", "", "alternation")]
    [InlineData("^a[b]{2}|cd", "", "alternation")]
    public void RegexpLikeSeekRange_ThatCannotCoverEveryMatch_FiresAsDroppedMatches(string pattern, string flags, string detail)
    {
        foreach (var collation in new[] { "Latin1_General_100_CI_AS", "Latin1_General_100_CS_AS", "Latin1_General_100_BIN2", "SQL_Latin1_General_CP1_CI_AS" })
        {
            var finding = Assert.Single(ScanSqlWithCatalog(RegexpGapQuery(pattern, flags, collation)));

            Assert.Equal(SargabilityFindingKind.RegexpSeekDropsMatches, finding.Kind);
            Assert.Equal(detail, finding.Detail);
        }
    }

    [Theory]
    [InlineData("^ab")]
    [InlineData("^ab+")]
    [InlineData("^ab+|^abc")]
    [InlineData("^ab+|^ab")]
    [InlineData("^ab+(c|d)")]
    [InlineData("^ab+[|]cd")]
    [InlineData(@"^ab+\|cd")]
    [InlineData("^[ab]+c")]
    [InlineData("^[ab]+")]
    [InlineData("^[ab]c")]
    [InlineData("^a[bc]?c")]
    [InlineData("^a[b]?")]
    [InlineData("^a[b]*c")]
    [InlineData("^[bb]?c")]
    [InlineData("^[aA]?c")]
    [InlineData("^ab[b]{2}")]
    [InlineData("^ab[c]{1}")]
    [InlineData("^ab[c]{0,2}")]
    [InlineData("^a[B]{2}")]
    [InlineData("^[b]c")]
    [InlineData("^ab[c]{2}x(y)")]
    public void RegexpLikeSeekRange_ThatCoversEveryMatchOrIsNotProven_DoesNotFire(string pattern)
    {
        Assert.Empty(ScanSqlWithCatalog(RegexpGapQuery(pattern, string.Empty, "Latin1_General_100_CI_AS")));
    }

    [Theory]
    [InlineData("Japanese_CI_AS")]
    [InlineData("Czech_CI_AS")]
    [InlineData("Turkish_CI_AS")]
    [InlineData("")]
    public void RegexpLikeSeekRange_OnACollationThatIsNotModelled_DoesNotFire(string collation)
    {
        Assert.Empty(ScanSqlWithCatalog(RegexpGapQuery("^ab+|cd", string.Empty, collation)));
        Assert.Empty(ScanSqlWithCatalog(RegexpGapQuery("^[ab]?c", string.Empty, collation)));
        Assert.Empty(ScanSqlWithCatalog(RegexpGapQuery("^a[b]{2}", string.Empty, collation)));
    }

    [Theory]
    [InlineData("^ab+|cde", "VARCHAR(2)")]
    [InlineData("^a[b]{2}", "VARCHAR(3)")]
    [InlineData("^[ab]?c", "VARCHAR(1)")]
    [InlineData("^ab+|cd", "INT")]
    public void RegexpLikeSeekRange_WhereNoValueTheColumnCanHoldFallsOutside_DoesNotFire(string pattern, string type)
    {
        var sql = RegexpGapQuery(pattern, string.Empty, "Latin1_General_100_CI_AS")
            .Replace("VARCHAR(40) COLLATE Latin1_General_100_CI_AS", type.Replace(" NOT NULL", string.Empty, StringComparison.Ordinal) + (type.StartsWith("INT", StringComparison.Ordinal) ? string.Empty : " COLLATE Latin1_General_100_CI_AS"), StringComparison.Ordinal);

        Assert.Empty(ScanSqlWithCatalog(sql));
    }

    [Theory]
    [InlineData("WHERE NOT REGEXP_LIKE(DisplayName, '^ab+|cd')")]
    [InlineData("WHERE REGEXP_LIKE(DisplayName, '^ab+|cd') OR DisplayName = 'zz'")]
    [InlineData("WHERE REGEXP_LIKE(DisplayName, '^ab+|cd') OR DisplayName LIKE '%b'")]
    [InlineData("WHERE REGEXP_LIKE(DisplayName, '^ab+|cd', 'm') OR DisplayName LIKE '%b'")]
    [InlineData("WHERE CASE WHEN REGEXP_LIKE(DisplayName, '^ab+|cd') THEN 1 ELSE 0 END = 1")]
    [InlineData("WHERE UserId = 1 AND REGEXP_LIKE(DisplayName, '^ab+|cd')")]
    [InlineData("WHERE REGEXP_LIKE(LOWER(DisplayName), '^ab+|cd')")]
    [InlineData("WHERE REGEXP_LIKE(DisplayName, @pattern)")]
    [InlineData("WHERE REGEXP_LIKE(DisplayName, '^ab+|cd', @flags)")]
    [InlineData("WHERE REGEXP_LIKE(DisplayName, '^ab+|cd', 'x')")]
    public void RegexpLikeSeekRange_WhereNoSeekOrNoKnownPatternCanHappen_DoesNotFire(string where) =>
        Assert.DoesNotContain(
            ScanSqlWithCatalog(RegexpGapQuery("^ab+|cd", string.Empty, "Latin1_General_100_CI_AS")
                .Replace("WHERE REGEXP_LIKE(DisplayName, '^ab+|cd')", "DECLARE @pattern VARCHAR(40) = '^ab+|cd', @flags VARCHAR(10) = 'c'; SELECT UserId FROM dbo.Users " + where, StringComparison.Ordinal)
                .Replace("SELECT UserId FROM dbo.Users DECLARE", "DECLARE", StringComparison.Ordinal)),
            finding => finding.Kind == SargabilityFindingKind.RegexpSeekDropsMatches);

    [Fact]
    public void RegexpLikeSeekRange_WithTheRegexpAsAConjunctOnAnotherColumn_Fires() =>
        Assert.Contains(
            ScanSqlWithCatalog(RegexpGapQuery("^ab+|cd", string.Empty, "Latin1_General_100_CI_AS")
                .Replace("WHERE REGEXP_LIKE(DisplayName, '^ab+|cd')", "WHERE UserId % 2 = 0 AND REGEXP_LIKE(DisplayName, '^ab+|cd')", StringComparison.Ordinal)),
            finding => finding.Kind == SargabilityFindingKind.RegexpSeekDropsMatches && finding.Detail == "alternation");

    [Theory]
    [InlineData("AND DisplayName LIKE 'ab%'")]
    [InlineData("AND DisplayName = 'cd'")]
    [InlineData("AND DisplayName <> 'zz'")]
    [InlineData("AND LEN(DisplayName) > 1")]
    [InlineData("AND (DisplayName = 'a' OR UserId = 1)")]
    [InlineData("AND REGEXP_LIKE(DisplayName, '^c')")]
    public void RegexpLikeSeekRange_WithAnotherConjunctOnTheSameColumn_DoesNotFire(string conjunct)
    {
        foreach (var flagged in new[] { ("^ab+|cd", string.Empty), ("^ab", ", 'm'") })
        {
            var sql = RegexpGapQuery(flagged.Item1, flagged.Item2, "Latin1_General_100_CI_AS")
                .TrimEnd(';') + " " + conjunct + ";";

            Assert.DoesNotContain(ScanSqlWithCatalog(sql), finding => finding.Kind == SargabilityFindingKind.RegexpSeekDropsMatches && finding.Detail is "alternation" or "m");
        }
    }

    [Theory]
    [InlineData("WITH (FORCESCAN)")]
    [InlineData("WITH (INDEX(0))")]
    [InlineData("WITH (INDEX = 0)")]
    [InlineData("WITH (NOLOCK, FORCESCAN)")]
    [InlineData("AS u WITH (FORCESCAN)")]
    public void RegexpLikeSeekRange_OnATableWhoseScanIsForced_DoesNotFire(string hint)
    {
        foreach (var (pattern, flags) in new[] { ("^ab+|cd", string.Empty), ("^ab", ", 'm'") })
        {
            var sql = RegexpGapQuery(pattern, flags, "Latin1_General_100_CI_AS")
                .Replace("FROM dbo.Users", $"FROM dbo.Users {hint}", StringComparison.Ordinal);

            Assert.DoesNotContain(ScanSqlWithCatalog(sql), finding => finding.Kind == SargabilityFindingKind.RegexpSeekDropsMatches);
        }
    }

    [Fact]
    public void RegexpLikeSeekRange_WithATableHintQueryOption_DoesNotFire()
    {
        var sql = RegexpGapQuery("^ab+|cd", string.Empty, "Latin1_General_100_CI_AS").TrimEnd(';') + " OPTION (TABLE HINT(dbo.Users, FORCESCAN));";

        Assert.DoesNotContain(ScanSqlWithCatalog(sql), finding => finding.Kind == SargabilityFindingKind.RegexpSeekDropsMatches);
    }

    [Theory]
    [InlineData("WITH (NOLOCK)")]
    [InlineData("WITH (FORCESEEK)")]
    [InlineData("WITH (READUNCOMMITTED)")]
    [InlineData("WITH (INDEX(IX_Users_DisplayName))")]
    public void RegexpLikeSeekRange_OnATableWithAHintThatKeepsTheSeek_Fires(string hint)
    {
        var sql = RegexpGapQuery("^ab+|cd", string.Empty, "Latin1_General_100_CI_AS").Replace("FROM dbo.Users", $"FROM dbo.Users {hint}", StringComparison.Ordinal);

        Assert.Contains(ScanSqlWithCatalog(sql), finding => finding.Kind == SargabilityFindingKind.RegexpSeekDropsMatches);
    }

    [Theory]
    [InlineData("([DisplayName] like 'ab%')", false, true)]
    [InlineData("([DisplayName]<>'cd')", false, true)]
    [InlineData("([UserId]>(0))", false, false)]
    [InlineData("([DisplayName] like 'ab%')", true, false)]
    public void RegexpLikeSeekRange_WithACheckConstraintOnTheColumn_FiresOnlyWhereNothingCanRuleOutTheValues(string definition, bool disabled, bool silent)
    {
        var sql = RegexpGapQuery("^ab+|cd", string.Empty, "Latin1_General_100_CI_AS");
        var result = SqlScriptParser.ParseText("test.sql", sql);
        var catalog = CatalogBuilder.Build([result]);
        catalog.AddCheckConstraint(new CatalogCheckConstraint("CK_Users", "dbo.Users", IsNotTrusted: false, IsDisabled: disabled, definition));
        var lineage = LineageResolver.Resolve(catalog, [result]);

        var fired = NonSargablePredicateScanner.Scan(result, catalog, lineage).Any(finding => finding.Kind == SargabilityFindingKind.RegexpSeekDropsMatches);

        Assert.Equal(!silent, fired);
    }

    [Theory]
    [MemberData(nameof(Tier1RegexpSeekDropsMatchesEngineAgreementTests.NextValueCases), MemberType = typeof(Tier1RegexpSeekDropsMatchesEngineAgreementTests))]
    public void RegexpLikeSeekRange_OnTheValueAfterTheRange_FiresOnlyWhereTheServerLosesIt(string collation, string type, string pattern, bool fires)
    {
        var sql = RegexpGapQuery(pattern, string.Empty, collation, $"{type}(10)");

        Assert.Equal(fires, ScanSqlWithCatalog(sql).Any(finding => finding.Kind == SargabilityFindingKind.RegexpSeekDropsMatches));
    }

    [Theory]
    [InlineData("^ab+|^cd$", "CHAR(10)", false)]
    [InlineData("^ab+|^cd$", "NCHAR(10)", false)]
    [InlineData("^ab+|^cd$", "VARCHAR(10)", true)]
    [InlineData("^ab+|^cd$", "NVARCHAR(10)", true)]
    [InlineData("^[ab]?c$", "CHAR(10)", false)]
    [InlineData("^[ab]?c$", "VARCHAR(10)", true)]
    [InlineData("^[ab]?d$", "VARCHAR(10)", true)]
    [InlineData("^ab+|cd$", "CHAR(10)", false)]
    [InlineData("^ab+|cd$", "VARCHAR(10)", true)]
    [InlineData("^ab+|cd", "CHAR(10)", true)]
    [InlineData("^ab+|cd", "NCHAR(10)", true)]
    [InlineData("^[ab]?c", "CHAR(10)", true)]
    [InlineData("^[ab]?", "CHAR(10)", true)]
    [InlineData("^ab+|cd", "CHAR(2)", true)]
    [InlineData("^ab+|cd", "CHAR(3)", true)]
    [InlineData("^ab+|cd", "NCHAR(3)", true)]
    [InlineData("^ab+|cd", "VARCHAR(2)", true)]
    [InlineData("^ab+|cd", "NVARCHAR(2)", true)]
    [InlineData("^ab+|cde", "VARCHAR(2)", false)]
    [InlineData("^ab+|cd", "NVARCHAR(3)", true)]
    [InlineData("^a[b]{2}", "CHAR(4)", true)]
    [InlineData("^a[b]{2}", "CHAR(3)", false)]
    public void RegexpLikeSeekRange_OnAColumnThatPadsOrHasALimitedLength_FiresOnlyForValuesTheColumnCanHold(string pattern, string type, bool fires)
    {
        var sql = RegexpGapQuery(pattern, string.Empty, "Latin1_General_100_CI_AS", type);

        Assert.Equal(fires, ScanSqlWithCatalog(sql).Any(finding => finding.Kind == SargabilityFindingKind.RegexpSeekDropsMatches));
    }

    [Theory]
    [InlineData("Latin1_General_CI_AS", true)]
    [InlineData("Latin1_General_100_CI_AI", true)]
    [InlineData("Latin1_General_100_CS_AS", true)]
    [InlineData("Latin1_General_BIN", true)]
    [InlineData("Latin1_General_100_BIN2", true)]
    [InlineData("Latin1_General_100_CI_AS_SC_UTF8", true)]
    [InlineData("Latin1_General_100_CS_AS_SC_UTF8", true)]
    [InlineData("SQL_Latin1_General_CP1_CI_AS", true)]
    [InlineData("SQL_Latin1_General_CP1_CS_AS", true)]
    [InlineData("Latin1_General_100_CI_AS_KS_WS", false)]
    [InlineData("Latin1_General_140_CI_AS", false)]
    [InlineData("Latin1_General_100_CS_AI", false)]
    [InlineData("Latin1_General_100_CI_AI_SC_UTF8", false)]
    [InlineData("SQL_Latin1_General_CP850_CI_AS", false)]
    [InlineData("SQL_Latin1_General_CP1_CI_AI", false)]
    public void RegexpLikeSeekRange_FiresOnlyOnTheCollationsTheRangeWasCheckedOn(string collation, bool fires) =>
        Assert.Equal(fires, ScanSqlWithCatalog(RegexpGapQuery("^ab+|cd", string.Empty, collation)).Any(finding => finding.Kind == SargabilityFindingKind.RegexpSeekDropsMatches));

    [Theory]
    [InlineData("")]
    [InlineData("^")]
    [InlineData("^ab{")]
    [InlineData("^ab{x")]
    [InlineData("^ab{,2}|cd")]
    [InlineData("^ab{2,1}|cd")]
    [InlineData("^ab{99999999999}")]
    [InlineData("^ab{99999999999}|cd")]
    [InlineData("^ab{99999999999,}|cd")]
    [InlineData("^ab{2147483648,}|cd")]
    [InlineData("^ab{12345}|cd")]
    [InlineData("^a[b]{99999999999}")]
    [InlineData("^a[b]{99999999999,}")]
    [InlineData("^[ab]{0,99999999999}c")]
    [InlineData("^[ab]{99999999999}c")]
    [InlineData("^ab{٢}|cd")]
    [InlineData("^a[b]{٢}")]
    [InlineData("^[ab]{٠,٢}c")]
    [InlineData("^ab\\")]
    [InlineData("^ab+\\")]
    [InlineData("^ab+[")]
    [InlineData("^ab+|[a")]
    [InlineData("^ab+|(")]
    [InlineData("^ab+)|cd")]
    [InlineData("^a[b]{2")]
    [InlineData("^[ab")]
    [InlineData("^ab+(?i)|cd")]
    [InlineData("^ab+(?#c)|cd")]
    [InlineData("^ab+\\Q|\\Ecd")]
    [InlineData("^ab+|")]
    [InlineData("^ab++|cd")]
    [InlineData("^ab+*|cd")]
    [InlineData("^ab??+|cd")]
    [InlineData("^[ab]?+c")]
    [InlineData("^a[b]{2}+")]
    [InlineData("^a[b]{2}{2}")]
    public void RegexpLikeSeekRange_OnUnusualPatterns_FinishesWithoutThrowing(string pattern)
    {
        var sql = RegexpGapQuery(pattern, string.Empty, "Latin1_General_100_CI_AS") + "\nSELECT UserId FROM dbo.Users WHERE REGEXP_LIKE(DisplayName, '^ab+|cd');";

        var finding = Assert.Single(ScanSqlWithCatalog(sql), f => f.Kind == SargabilityFindingKind.RegexpSeekDropsMatches);

        Assert.Equal(sql.Split('\n').Length, finding.Line);
    }

    [Fact]
    public void RegexpLikeSeekRange_OnAnUnindexedColumn_DoesNotFire() =>
        Assert.Empty(ScanSqlWithCatalog(RegexpGapQuery("^ab+|cd", string.Empty, "Latin1_General_100_CI_AS")
            .Replace("CREATE INDEX IX_Users_DisplayName ON dbo.Users(DisplayName);", string.Empty, StringComparison.Ordinal)));

    private static string RegexpGapQuery(string pattern, string flags, string collation, string type = "VARCHAR(40)") =>
        RegexpQuery(pattern)
            .Replace("DisplayName NVARCHAR(40) NOT NULL", collation.Length == 0 ? $"DisplayName {type} NOT NULL" : $"DisplayName {type} COLLATE {collation} NOT NULL", StringComparison.Ordinal)
            .Replace($"'{pattern}')", $"'{pattern}'{flags})", StringComparison.Ordinal);

    private static string RegexpQuery(string pattern) =>
        $"""
        CREATE TABLE dbo.Users (UserId INT NOT NULL PRIMARY KEY, DisplayName NVARCHAR(40) NOT NULL);
        GO
        CREATE INDEX IX_Users_DisplayName ON dbo.Users(DisplayName);
        GO
        SELECT UserId FROM dbo.Users WHERE REGEXP_LIKE(DisplayName, '{pattern}');
        """;

    [Fact]
    public void WildcardColumnInFunction_HavingCountStar_DoesNotCrashAndDoesNotFire()
    {

        var findings = ScanFixture("WILDCARD_COLUMN_IN_FUNCTION_clean.sql");

        Assert.Empty(findings);
    }

    [Fact]
    public void FunctionWrappedColumn_AggregateInHaving_DoesNotFire()
    {

        var findings = ScanFixture("FUNCTION_WRAPPED_COLUMN_having_aggregate_clean.sql");

        Assert.Empty(findings);
    }

    [Theory]
    [InlineData("PRODUCT(Qty) > 5")]
    [InlineData("JSON_ARRAYAGG(Qty) IS NOT NULL")]
    [InlineData("JSON_OBJECTAGG('q':Qty) IS NOT NULL")]
    [InlineData("APPROX_PERCENTILE_CONT(0.5) WITHIN GROUP (ORDER BY Qty) > 5")]
    public void FunctionWrappedColumn_NewerAggregateInHaving_DoesNotFire(string predicate)
    {
        var findings = ScanSql($"""
            CREATE TABLE dbo.OrderLines (OrderId INT NOT NULL, Qty INT NOT NULL);
            GO
            CREATE INDEX IX_OrderLines_Qty ON dbo.OrderLines(Qty);
            GO
            SELECT OrderId FROM dbo.OrderLines GROUP BY OrderId HAVING {predicate};
            """);

        Assert.Empty(findings);
    }

    [Fact]
    public void FunctionWrappedColumn_ScalarFunctionInHaving_StillFires()
    {

        var findings = ScanFixture("FUNCTION_WRAPPED_COLUMN_having_scalar_fires.sql");

        var finding = Assert.Single(findings);
        Assert.Equal(SargabilityFindingKind.DateFunctionOnColumn, finding.Kind);
        Assert.Equal("SomeDate", finding.ColumnName);
        Assert.Equal("YEAR", finding.Detail);
    }

    [Fact]
    public void FunctionWrappedColumn_HavingDateRange_DoesNotFire()
    {

        var findings = ScanFixture("FUNCTION_WRAPPED_COLUMN_having_scalar_clean.sql");

        Assert.Empty(findings);
    }

    [Fact]
    public void FunctionWrappedColumn_InsideSelectListCase_DoesNotFire()
    {

        var findings = ScanFixture("FUNCTION_WRAPPED_COLUMN_select_list_case_clean.sql");

        Assert.Empty(findings);
    }

    [Fact]
    public void FunctionWrappedColumn_InJoinOnClause_StillFires()
    {

        var findings = ScanFixture("FUNCTION_WRAPPED_COLUMN_join_on_fires.sql");

        var finding = Assert.Single(findings);
        Assert.Equal(SargabilityFindingKind.DateFunctionOnColumn, finding.Kind);
        Assert.Equal("CreatedAt", finding.ColumnName);
        Assert.Equal("YEAR", finding.Detail);
    }

    [Fact]
    public void FunctionWrappedColumn_JoinOnDateRange_DoesNotFire()
    {

        var findings = ScanFixture("FUNCTION_WRAPPED_COLUMN_join_on_clean.sql");

        Assert.Empty(findings);
    }

    [Fact]
    public void FunctionWrappedColumn_InMergeMatchedFilter_Fires()
    {
        var findings = ScanSql("""
            CREATE TABLE dbo.Orders (OrderId INT NOT NULL PRIMARY KEY, Notes VARCHAR(200) NOT NULL);
            CREATE TABLE dbo.OrdersStaging (OrderId INT NOT NULL PRIMARY KEY, Notes VARCHAR(200) NOT NULL);
            GO
            MERGE dbo.Orders AS target
            USING dbo.OrdersStaging AS source
            ON target.OrderId = source.OrderId
            WHEN MATCHED AND UPPER(target.Notes) = 'X' THEN
                UPDATE SET Notes = source.Notes;
            """);

        var finding = Assert.Single(findings);
        Assert.Equal(SargabilityFindingKind.CaseFoldOnColumn, finding.Kind);
        Assert.Equal("Notes", finding.ColumnName);
    }

    [Fact]
    public void BetweenPredicate_OutsideFilterContext_DoesNotFire()
    {
        var findings = ScanSql("""
            CREATE TABLE dbo.Orders (OrderId INT NOT NULL PRIMARY KEY, Age INT NOT NULL);
            GO
            SELECT CASE WHEN CAST(Age AS BIGINT) BETWEEN 1 AND 10 THEN 1 ELSE 0 END FROM dbo.Orders;
            """);

        Assert.Empty(findings);
    }

    [Fact]
    public void InPredicate_OutsideFilterContext_DoesNotFire()
    {
        var findings = ScanSql("""
            CREATE TABLE dbo.Orders (OrderId INT NOT NULL PRIMARY KEY, Age INT NOT NULL);
            GO
            SELECT CASE WHEN CAST(Age AS BIGINT) IN (1, 2) THEN 1 ELSE 0 END FROM dbo.Orders;
            """);

        Assert.Empty(findings);
    }

    [Fact]
    public void LikePredicate_OutsideFilterContext_DoesNotFire()
    {
        var findings = ScanSql("""
            CREATE TABLE dbo.Orders (OrderId INT NOT NULL PRIMARY KEY, Notes VARCHAR(200) NOT NULL);
            GO
            SELECT CASE WHEN Notes LIKE '%X' THEN 1 ELSE 0 END FROM dbo.Orders;
            """);

        Assert.Empty(findings);
    }

    [Fact]
    public void LikePredicate_FirstExpressionNotAColumnReference_DoesNotFireAsLikePattern()
    {
        var findings = ScanSql("""
            CREATE TABLE dbo.Orders (OrderId INT NOT NULL PRIMARY KEY, Notes VARCHAR(200) NOT NULL);
            GO
            SELECT OrderId FROM dbo.Orders WHERE UPPER(Notes) LIKE '%X';
            """);

        Assert.DoesNotContain(findings, f => f.Kind is SargabilityFindingKind.LeadingWildcardLike);
    }

    [Fact]
    public void BetweenPredicate_InsideUnsatisfiableAndBranch_EliminatedByNormalization()
    {
        var findings = ScanSql("""
            CREATE TABLE dbo.Orders (OrderId INT NOT NULL PRIMARY KEY, Age INT NOT NULL);
            GO
            SELECT OrderId FROM dbo.Orders WHERE OrderId = 1 AND OrderId = 2 AND Age BETWEEN 1 AND 10;
            """);

        Assert.Empty(findings);
    }

    [Fact]
    public void InPredicate_InsideUnsatisfiableAndBranch_EliminatedByNormalization()
    {
        var findings = ScanSql("""
            CREATE TABLE dbo.Orders (OrderId INT NOT NULL PRIMARY KEY, Age INT NOT NULL);
            GO
            SELECT OrderId FROM dbo.Orders WHERE OrderId = 1 AND OrderId = 2 AND CAST(Age AS BIGINT) IN (1, 2);
            """);

        Assert.Empty(findings);
    }

    [Fact]
    public void LikePredicate_InsideUnsatisfiableAndBranch_EliminatedByNormalization()
    {
        var findings = ScanSql("""
            CREATE TABLE dbo.Orders (OrderId INT NOT NULL PRIMARY KEY, Notes VARCHAR(200) NOT NULL);
            GO
            SELECT OrderId FROM dbo.Orders WHERE OrderId = 1 AND OrderId = 2 AND Notes LIKE 'A%';
            """);

        Assert.Empty(findings);
    }

    [Fact]
    public void ColumnArithmetic_ParenthesizedColumnOperand_StillFinds()
    {
        var findings = ScanSql("""
            CREATE TABLE dbo.Products (ProductId INT NOT NULL PRIMARY KEY, UnitPrice DECIMAL(10,2) NOT NULL);
            GO
            SELECT ProductId FROM dbo.Products WHERE (UnitPrice) + 1 > 5;
            """);

        var finding = Assert.Single(findings);
        Assert.Equal(SargabilityFindingKind.ColumnArithmetic, finding.Kind);
        Assert.Equal("UnitPrice", finding.ColumnName);
    }

    [Fact]
    public void ColumnArithmetic_UnaryNegatedColumnOperand_StillFinds()
    {
        var findings = ScanSql("""
            CREATE TABLE dbo.Products (ProductId INT NOT NULL PRIMARY KEY, UnitPrice DECIMAL(10,2) NOT NULL);
            GO
            SELECT ProductId FROM dbo.Products WHERE -UnitPrice + 1 > 5;
            """);

        var finding = Assert.Single(findings);
        Assert.Equal(SargabilityFindingKind.ColumnArithmetic, finding.Kind);
        Assert.Equal("UnitPrice", finding.ColumnName);
    }

    [Fact]
    public void ColumnArithmetic_CastWrappedColumnOperand_StillFinds()
    {
        var findings = ScanSql("""
            CREATE TABLE dbo.Products (ProductId INT NOT NULL PRIMARY KEY, UnitPrice INT NOT NULL);
            GO
            SELECT ProductId FROM dbo.Products WHERE CAST(UnitPrice AS BIGINT) + 1 > 5;
            """);

        var finding = Assert.Single(findings);
        Assert.Equal(SargabilityFindingKind.ColumnArithmetic, finding.Kind);
        Assert.Equal("UnitPrice", finding.ColumnName);
    }

    [Fact]
    public void ColumnArithmetic_ConvertWrappedColumnOperand_StillFinds()
    {
        var findings = ScanSql("""
            CREATE TABLE dbo.Products (ProductId INT NOT NULL PRIMARY KEY, UnitPrice INT NOT NULL);
            GO
            SELECT ProductId FROM dbo.Products WHERE CONVERT(BIGINT, UnitPrice) + 1 > 5;
            """);

        var finding = Assert.Single(findings);
        Assert.Equal(SargabilityFindingKind.ColumnArithmetic, finding.Kind);
        Assert.Equal("UnitPrice", finding.ColumnName);
    }

    [Fact]
    public void ColumnArithmetic_NestedParenthesizedArithmeticOperand_StillFinds()
    {
        var findings = ScanSql("""
            CREATE TABLE dbo.Products (ProductId INT NOT NULL PRIMARY KEY, UnitPrice INT NOT NULL);
            GO
            SELECT ProductId FROM dbo.Products WHERE (UnitPrice + 1) + 2 > 5;
            """);

        var finding = Assert.Single(findings);
        Assert.Equal(SargabilityFindingKind.ColumnArithmetic, finding.Kind);
        Assert.Equal("UnitPrice", finding.ColumnName);
    }

    [Fact]
    public void ColumnArithmetic_SimpleCaseWrappedColumnOperand_StillFinds()
    {
        var findings = ScanSql("""
            CREATE TABLE dbo.Products (ProductId INT NOT NULL PRIMARY KEY, UnitPrice INT NOT NULL);
            GO
            SELECT ProductId FROM dbo.Products WHERE (CASE UnitPrice WHEN 1 THEN 2 ELSE 3 END) + 1 > 5;
            """);

        var finding = Assert.Single(findings);
        Assert.Equal(SargabilityFindingKind.ColumnArithmetic, finding.Kind);
        Assert.Equal("UnitPrice", finding.ColumnName);
    }

    [Fact]
    public void ColumnArithmetic_IifPredicateAndOfComparisonAndIsNull_FindsColumnThroughIsNullBranch()
    {
        var findings = ScanSql("""
            CREATE TABLE dbo.Products (ProductId INT NOT NULL PRIMARY KEY, UnitPrice INT NULL);
            GO
            SELECT ProductId FROM dbo.Products WHERE IIF(1 = 1 AND UnitPrice IS NULL, ProductId, 0) + 1 > 5;
            """);

        var finding = Assert.Single(findings);
        Assert.Equal(SargabilityFindingKind.ColumnArithmetic, finding.Kind);
        Assert.Equal("UnitPrice", finding.ColumnName);
    }

    [Fact]
    public void ColumnArithmetic_IifPredicateNegatingAnUnmatchedShape_FallsThroughToThenExpression()
    {
        var findings = ScanSql("""
            CREATE TABLE dbo.Products (ProductId INT NOT NULL PRIMARY KEY, UnitPrice INT NOT NULL);
            GO
            SELECT ProductId FROM dbo.Products WHERE IIF(NOT (1 BETWEEN 1 AND 2), ProductId, 0) + 1 > 5;
            """);

        var finding = Assert.Single(findings);
        Assert.Equal(SargabilityFindingKind.ColumnArithmetic, finding.Kind);
        Assert.Equal("ProductId", finding.ColumnName);
    }

    [Fact]
    public void CharindexOrLeftOnColumn_LeftWithNonLiteralLength_ReportsAFunctionWrappedColumnWithoutThePrefixAdvice()
    {
        var findings = ScanSql("""
            CREATE TABLE dbo.Products (ProductId INT NOT NULL PRIMARY KEY, Sku VARCHAR(50) NOT NULL);
            GO
            DECLARE @n INT = 3;
            SELECT ProductId FROM dbo.Products WHERE LEFT(Sku, @n) = 'ABC';
            """);

        var finding = Assert.Single(findings);
        Assert.Equal(SargabilityFindingKind.FunctionWrappedColumn, finding.Kind);
        Assert.Equal("LEFT", finding.Detail);
    }

    [Fact]
    public void IifComparisonConstant_StripsWrapper_WhenOneZeroMatchesOppositeTruth()
    {
        var findings = ScanSql("""
            CREATE TABLE dbo.Products (ProductId INT NOT NULL PRIMARY KEY, Sku VARCHAR(50) NOT NULL);
            CREATE INDEX IX_Products_Sku ON dbo.Products (Sku);
            GO
            SELECT ProductId FROM dbo.Products WHERE IIF(Sku = 'ABC', 1, 0) = 1;
            SELECT ProductId FROM dbo.Products WHERE 0 <> IIF(Sku = 'ABC', 1, 0);
            SELECT ProductId FROM dbo.Products WHERE IIF(EXISTS (SELECT 1 FROM dbo.Products p2 WHERE p2.Sku = dbo.Products.Sku), 1, 0) = 0;
            """);

        Assert.Empty(findings);
    }

    [Fact]
    public void IifComparisonConstant_StripsOuterIif_AndStillFlagsInnerWrappedColumn()
    {
        var findings = ScanSql("""
            CREATE TABLE dbo.Products (ProductId INT NOT NULL PRIMARY KEY, Sku VARCHAR(50) NOT NULL);
            CREATE INDEX IX_Products_Sku ON dbo.Products (Sku);
            GO
            SELECT ProductId FROM dbo.Products WHERE IIF(LTRIM(Sku) = 'ABC', 1, 0) = 1;
            """);

        var finding = Assert.Single(findings);
        Assert.Equal(SargabilityFindingKind.FunctionWrappedColumn, finding.Kind);
        Assert.Equal("LTRIM", finding.Detail);
    }

    [Fact]
    public void IifComparisonConstant_NonExistsZeroComparison_StillFlagsIifWrapper()
    {
        var findings = ScanSql("""
            CREATE TABLE dbo.Products (ProductId INT NOT NULL PRIMARY KEY, Sku VARCHAR(50) NOT NULL);
            CREATE INDEX IX_Products_Sku ON dbo.Products (Sku);
            GO
            SELECT ProductId FROM dbo.Products WHERE IIF(Sku <> 'ABC', 1, 0) = 0;
            """);

        var finding = Assert.Single(findings);
        Assert.Equal(SargabilityFindingKind.FunctionWrappedColumn, finding.Kind);
        Assert.Equal("IIF", finding.Detail);
    }
}
