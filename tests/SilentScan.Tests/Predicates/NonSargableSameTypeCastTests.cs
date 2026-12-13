using SilentScan.Core.Catalog;
using SilentScan.Core.Lineage;
using SilentScan.Core.Parsing;
using SilentScan.Core.Predicates;
using SilentScan.Core.Rules;

namespace SilentScan.Tests.Predicates;

public sealed class NonSargableSameTypeCastTests
{
    private static IReadOnlyList<SargabilityFinding> Scan(string columnType, string predicate, string? declaredParameterType = null)
    {
        var declared = columnType.EndsWith("NOT NULL", StringComparison.Ordinal) ? columnType : columnType + " NULL";
        var parameterType = declaredParameterType ?? columnType.Replace(" NOT NULL", string.Empty, StringComparison.Ordinal);
        var sql = $"CREATE TABLE dbo.t (c {declared}, filler CHAR(200) NULL);\nGO\nCREATE INDEX ix ON dbo.t (c);\nGO\nCREATE PROCEDURE dbo.p @p {parameterType} AS SELECT c FROM dbo.t WHERE {predicate};";
        var result = SqlScriptParser.ParseText("t.sql", sql);
        Assert.False(result.HasErrors, string.Join("; ", result.Errors.Select(e => e.Message)));
        var catalog = CatalogBuilder.Build([result]);
        return NonSargablePredicateScanner.Scan(result, catalog, LineageResolver.Resolve(catalog, [result]));
    }

    [Theory]
    [InlineData("VARCHAR(10)")]
    [InlineData("NVARCHAR(10)")]
    public void CastToTheColumnsOwnType_IsNotFlagged_BecauseTheEnginePlansASeek(string columnType)
    {
        Assert.True(SargShapeMatrix.Instance.PreservesSeek("cast-same-type", columnType));

        Assert.Empty(Scan(columnType, $"CAST(c AS {columnType}) = @p"));
    }

    [Theory]
    [InlineData("VARCHAR(10)")]
    [InlineData("NVARCHAR(10)")]
    public void CastToTheColumnsOwnType_IsFlagged_WhenTheColumnIsNotNull_BecauseTheEngineScans(string columnType)
    {
        Assert.False(SargShapeMatrix.Instance.PreservesSeek("cast-same-type", columnType + " NOT NULL"));

        Assert.Contains(Scan(columnType + " NOT NULL", $"CAST(c AS {columnType}) = @p"), f => f.Kind == SargabilityFindingKind.CastOrConvertOnColumn);
    }

    [Theory]
    [InlineData("VARCHAR(10) COLLATE Latin1_General_CI_AS", "VARCHAR(10)", "CAST(c AS VARCHAR(10))")]
    [InlineData("VARCHAR(10) COLLATE SQL_Latin1_General_CP1_CI_AS", "VARCHAR(10)", "TRY_CAST(c AS VARCHAR(10))")]
    [InlineData("CHAR(10) COLLATE Latin1_General_CI_AS", "CHAR(10)", "CONVERT(CHAR(10), c)")]
    [InlineData("VARCHAR(10) COLLATE Latin1_General_CI_AS", "VARCHAR(10)", "CAST(c AS VARCHAR(10)) COLLATE Latin1_General_CI_AS")]
    [InlineData("VARBINARY(10)", "VARBINARY(10)", "CAST(c AS VARBINARY(10))")]
    [InlineData("BINARY(10)", "BINARY(10)", "CAST(c AS BINARY(10))")]
    public void SameTypeCastOfANullableStringOrBinaryColumn_IsNotFlagged(string columnType, string parameterType, string wrapped) =>
        Assert.Empty(Scan(columnType, $"{wrapped} = @p", parameterType));

    [Theory]
    [InlineData("VARCHAR(10) COLLATE Latin1_General_CI_AS", "VARCHAR(10)", "CONVERT(VARCHAR(10), c, 0)")]
    [InlineData("VARCHAR(10) COLLATE Latin1_General_CI_AS", "VARCHAR(10)", "CAST(c AS VARCHAR(10)) COLLATE Latin1_General_CS_AS")]
    [InlineData("VARCHAR(10) COLLATE Latin1_General_CI_AS NOT NULL", "VARCHAR(10)", "CAST(c AS NVARCHAR(10)) COLLATE Latin1_General_CS_AS")]
    [InlineData("VARCHAR(10) COLLATE Latin1_General_CI_AS", "NVARCHAR(10)", "CAST(c AS NVARCHAR(MAX))")]
    [InlineData("VARBINARY(10)", "VARBINARY(10)", "CAST(c AS VARBINARY(20))")]
    [InlineData("VARBINARY(10) NOT NULL", "VARBINARY(10)", "CAST(c AS VARBINARY(10))")]
    public void CastTheEngineCannotRemove_IsFlagged(string columnType, string parameterType, string wrapped) =>
        Assert.Contains(Scan(columnType, $"{wrapped} = @p", parameterType), f => f.Kind == SargabilityFindingKind.CastOrConvertOnColumn);

    [Fact]
    public void CastToAnotherType_StillFlagged_BecauseTheEngineScans()
    {
        Assert.False(SargShapeMatrix.Instance.PreservesSeek("cast-varchar", "INT"));

        Assert.Contains(Scan("INT", "CAST(c AS VARCHAR(30)) = '1'"), f => f.Kind == SargabilityFindingKind.CastOrConvertOnColumn);
    }

    [Theory]
    [InlineData("VARCHAR(10)", "INT", "PARSE(c AS INT) = @p")]
    [InlineData("VARCHAR(10)", "DATE", "TRY_PARSE(c AS DATE) = @p")]
    public void ParseAndTryParseOnIndexedColumn_AreFlagged(string columnType, string parameterType, string predicate) =>
        Assert.NotEmpty(Scan(columnType, predicate, parameterType));

    [Fact]
    public void TryConvertWithNonLiteralStyle_IsFlagged_WhileLiteralStyleIsNot()
    {
        var sqlNonLiteral = "CREATE TABLE dbo.t (c INT NOT NULL);\nGO\nCREATE INDEX ix ON dbo.t (c);\nGO\nCREATE PROCEDURE dbo.p @p BIGINT, @style INT AS SELECT c FROM dbo.t WHERE TRY_CONVERT(BIGINT, c, @style) = @p;";
        var parsedNonLiteral = SqlScriptParser.ParseText("t.sql", sqlNonLiteral);
        var catalogNonLiteral = CatalogBuilder.Build([parsedNonLiteral]);
        Assert.Contains(
            NonSargablePredicateScanner.Scan(parsedNonLiteral, catalogNonLiteral, LineageResolver.Resolve(catalogNonLiteral, [parsedNonLiteral])),
            f => f.Kind == SargabilityFindingKind.CastOrConvertOnColumn);

        var sqlLiteral = "CREATE TABLE dbo.t (c INT NOT NULL);\nGO\nCREATE INDEX ix ON dbo.t (c);\nGO\nCREATE PROCEDURE dbo.p @p BIGINT AS SELECT c FROM dbo.t WHERE TRY_CONVERT(BIGINT, c, 0) = @p;";
        var parsedLiteral = SqlScriptParser.ParseText("t.sql", sqlLiteral);
        var catalogLiteral = CatalogBuilder.Build([parsedLiteral]);
        Assert.Empty(NonSargablePredicateScanner.Scan(parsedLiteral, catalogLiteral, LineageResolver.Resolve(catalogLiteral, [parsedLiteral])));
    }

    [Fact]
    public void CastOnLikeLhsIsFlagged_WhileAWidenedIntegerBetweenKeepsItsSeek()
    {
        Assert.Contains(
            Scan("VARCHAR(20) NOT NULL", "CAST(c AS VARCHAR(30)) LIKE 'abc%'"),
            f => f.Kind == SargabilityFindingKind.CastOrConvertOnColumn);

        Assert.DoesNotContain(
            Scan("SMALLINT NOT NULL", "CAST(c AS INT) BETWEEN @p AND @p", "BIGINT"),
            f => f.Kind == SargabilityFindingKind.CastOrConvertOnColumn);
    }
}
