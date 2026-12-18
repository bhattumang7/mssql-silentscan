using SilentScan.Core.Catalog;
using SilentScan.Core.Parsing;
using SilentScan.Core.Predicates;

namespace SilentScan.Tests.Predicates;

public sealed class Batch4BuiltinsAndSemanticsScannerTests
{
    private static IReadOnlyList<ControlFlowRiskFinding> Scan(string sql, int compat = 170)
    {
        var result = SqlScriptParser.ParseText("test.sql", sql);
        Assert.False(result.HasErrors, string.Join("; ", result.Errors.Select(e => e.Message)));
        var catalog = CatalogBuilder.Build([result]);
        catalog.CompatibilityLevel = compat;
        catalog.DefaultCollation = new SilentScan.Core.TypeInference.Collation("Latin1_General_100_CI_AS");
        return ControlFlowRiskScanner.Scan(result, catalog);
    }

    [Theory]
    [InlineData("CREATE TABLE dbo.T (Id INT NOT NULL, A INT NULL, B INT NOT NULL);\nGO\nSELECT Id, M, V FROM dbo.T UNPIVOT (V FOR M IN (A, B)) u;", true)]
    [InlineData("CREATE TABLE dbo.T (Id INT NOT NULL, A INT NOT NULL, B INT NOT NULL);\nGO\nSELECT Id, M, V FROM dbo.T UNPIVOT (V FOR M IN (A, B)) u;", false)]
    public void Unpivot_FiresOnlyWhenAnyInColumnIsNullable(string sql, bool fires) =>
        Assert.Equal(fires, Scan(sql).Any(f => f.Kind == ControlFlowRiskFindingKind.UnpivotDropsNullRows));

    [Theory]
    [InlineData("SELECT STUFF((SELECT ',' + 'a' FOR XML PATH('')), 1, 1, '');", true)]
    [InlineData("SELECT STUFF((SELECT ',' + 'a' FOR XML PATH(''), TYPE).value('.', 'NVARCHAR(MAX)'), 1, 1, '');", false)]
    public void ForXmlSubquery_WithoutType_Fires(string sql, bool fires) =>
        Assert.Equal(fires, Scan(sql).Any(f => f.Kind == ControlFlowRiskFindingKind.ForXmlMissingType));

    [Theory]
    [InlineData("CREATE TABLE dbo.T (R DECIMAL(18, 10) NOT NULL);\nGO\nSELECT PRODUCT(R) FROM dbo.T;", true)]
    [InlineData("CREATE TABLE dbo.T (R DECIMAL(18, 6) NOT NULL);\nGO\nSELECT PRODUCT(R) FROM dbo.T;", false)]
    public void Product_DecimalScaleAbove6_Fires(string sql, bool fires) =>
        Assert.Equal(fires, Scan(sql).Any(f => f.Kind == ControlFlowRiskFindingKind.ProductDecimalScaleNarrowed));

    [Theory]
    [InlineData("SELECT VECTORPROPERTY(CAST('[1,2]' AS VECTOR(2)), 'Dimension');", true)]
    [InlineData("SELECT VECTORPROPERTY(CAST('[1,2]' AS VECTOR(2)), 'Dimensions');", false)]
    [InlineData("SELECT VECTORPROPERTY(CAST('[1,2]' AS VECTOR(2)), 'BaseType ');", false)]
    public void VectorProperty_UnknownName_Fires(string sql, bool fires) =>
        Assert.Equal(fires, Scan(sql).Any(f => f.Kind == ControlFlowRiskFindingKind.VectorPropertyUnknownName));

    [Theory]
    [InlineData("SELECT value FROM GENERATE_SERIES(CAST(10 AS TINYINT), CAST(1 AS TINYINT));", true)]
    [InlineData("SELECT value FROM GENERATE_SERIES(1, 10, -1);", true)]
    [InlineData("SELECT value FROM GENERATE_SERIES(10, 1);", false)]
    public void GenerateSeries_EmptyRange_Fires(string sql, bool fires) =>
        Assert.Equal(fires, Scan(sql).Any(f => f.Kind == ControlFlowRiskFindingKind.GenerateSeriesEmptyRange));

    [Theory]
    [InlineData("CREATE PROCEDURE dbo.P @n INT AS SELECT value FROM GENERATE_SERIES(1, @n);", 160, true)]
    [InlineData("CREATE PROCEDURE dbo.P @n INT AS SELECT value FROM GENERATE_SERIES(1, @n);", 170, false)]
    public void GenerateSeries_ParameterBelowCompat170_FiresFixedEstimate(string sql, int compat, bool fires) =>
        Assert.Equal(fires, Scan(sql, compat).Any(f => f.Kind == ControlFlowRiskFindingKind.GenerateSeriesFixedEstimateBelow170));

    [Theory]
    [InlineData("SELECT DATE_BUCKET(day, 1, SYSDATETIMEOFFSET(), NULL);", true)]
    [InlineData("SELECT DATE_BUCKET(day, 1, CAST('2024-01-02T01:00:00+05:30' AS DATETIMEOFFSET));", true)]
    [InlineData("SELECT DATE_BUCKET(day, 1, CAST('2024-01-02T01:00:00' AS DATETIME2));", false)]
    public void DateBucket_NullOriginOrUtcOffset_Fires(string sql, bool fires) =>
        Assert.Equal(fires, Scan(sql).Any(f => f.Kind == ControlFlowRiskFindingKind.DateBucketUtcOrNullOrigin));

    [Theory]
    [InlineData("SELECT JSON_OBJECTAGG('k' : 1);", true)]
    [InlineData("SELECT DIFFERENCE('Ashcraft', 'Ashcroft');", true)]
    [InlineData("SELECT DATETIMEFROMPARTS(2024, 1, 1, 23, 59, 59, 999);", true)]
    [InlineData("SELECT DATETIMEFROMPARTS(2024, 1, 1, 12, 0, 0, 3);", false)]
    [InlineData("SELECT DATENAME(weekday, GETDATE());", true)]
    [InlineData("SET LANGUAGE English; SELECT DATENAME(weekday, GETDATE());", false)]
    [InlineData("SELECT REVERSE(N'😀a');", true)]
    [InlineData("SELECT REVERSE(N'😀a' COLLATE Latin1_General_100_CI_AS_SC);", false)]
    [InlineData("SELECT EDIT_DISTANCE('Alice', 'alice');", true)]
    [InlineData("SELECT 1e-315;", true)]
    [InlineData("SELECT 1e-300;", false)]
    [InlineData("SELECT TRY_PARSE('1,234.56' AS FLOAT USING 'en-US');", true)]
    [InlineData("SELECT TRY_PARSE('1,234.56' AS DECIMAL(10,2) USING 'en-US');", false)]
    [InlineData("SELECT FORMAT(1.23, 'F100');", true)]
    [InlineData("SELECT COMPRESS('');", true)]
    [InlineData("SELECT geography::Point(0, 0, 4326).STBuffer(0.005);", true)]
    [InlineData("SELECT geography::Point(0, 0, 4326).STBuffer(0.01);", false)]
    [InlineData("SELECT geography::Point(0, 0, 4326).BufferWithTolerance(1000, 0.0001, 1);", true)]
    [InlineData("SELECT geometry::Point(1, 2, 0).STEnvelope();", true)]
    public void Batch4BuiltinRules_MatchExpectedOutcome(string sql, bool fires) =>
        Assert.Equal(fires, Scan(sql).Count > 0);
}
