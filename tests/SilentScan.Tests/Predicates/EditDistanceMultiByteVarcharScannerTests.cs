using SilentScan.Core.Catalog;
using SilentScan.Core.Parsing;
using SilentScan.Core.Predicates;

namespace SilentScan.Tests.Predicates;

public sealed class EditDistanceMultiByteVarcharScannerTests
{
    private static IReadOnlyList<EditDistanceMultiByteVarcharFinding> Scan(string sql)
    {
        var result = SqlScriptParser.ParseText("test.sql", sql);
        Assert.False(result.HasErrors, string.Join("; ", result.Errors.Select(e => e.Message)));
        var catalog = CatalogBuilder.Build([result]);
        return EditDistanceMultiByteVarcharScanner.Scan(result, catalog);
    }

    [Theory]
    [InlineData("EDIT_DISTANCE_SIMILARITY(t.A, t.B)")]
    [InlineData("EDIT_DISTANCE_SIMILARITY(t.A, N'cafe')")]
    public void Fires_EditDistanceSimilarity_OnUtf8Varchar(string call)
    {
        var sql = $"""
            CREATE TABLE dbo.T (
                A VARCHAR(20) COLLATE Latin1_General_100_CI_AS_SC_UTF8 NOT NULL,
                B VARCHAR(20) COLLATE Latin1_General_100_CI_AS_SC_UTF8 NOT NULL
            );
            SELECT {call} FROM dbo.T AS t;
            """;

        var finding = Assert.Single(Scan(sql));
        Assert.Equal("EDIT_DISTANCE_SIMILARITY", finding.FunctionName);
        Assert.Equal("Latin1_General_100_CI_AS_SC_UTF8", finding.CollationName);
    }

    [Theory]
    [InlineData("EDIT_DISTANCE(t.A, t.B)", "EDIT_DISTANCE")]
    [InlineData("EDIT_DISTANCE_SIMILARITY(t.A, t.B)", "EDIT_DISTANCE_SIMILARITY")]
    [InlineData("JARO_WINKLER_DISTANCE(t.A, t.B)", "JARO_WINKLER_DISTANCE")]
    [InlineData("JARO_WINKLER_SIMILARITY(t.A, t.B)", "JARO_WINKLER_SIMILARITY")]
    public void Fires_AllFourFunctions_OnDbcsVarchar(string call, string expectedFunction)
    {
        var sql = $"""
            CREATE TABLE dbo.T (
                A VARCHAR(20) COLLATE Japanese_CI_AS NOT NULL,
                B VARCHAR(20) COLLATE Japanese_CI_AS NOT NULL
            );
            SELECT {call} FROM dbo.T AS t;
            """;

        var finding = Assert.Single(Scan(sql));
        Assert.Equal(expectedFunction, finding.FunctionName);
        Assert.Equal("Japanese_CI_AS", finding.CollationName);
    }

    [Theory]
    [InlineData("EDIT_DISTANCE(t.U, t.U)", "VARCHAR(20) COLLATE Latin1_General_100_CI_AS_SC_UTF8")]
    [InlineData("JARO_WINKLER_DISTANCE(t.U, t.U)", "VARCHAR(20) COLLATE Latin1_General_100_CI_AS_SC_UTF8")]
    [InlineData("JARO_WINKLER_SIMILARITY(t.U, t.U)", "VARCHAR(20) COLLATE Latin1_General_100_CI_AS_SC_UTF8")]
    [InlineData("EDIT_DISTANCE_SIMILARITY(t.U, t.U)", "VARCHAR(20) COLLATE Latin1_General_CI_AS")]
    [InlineData("EDIT_DISTANCE(t.U, t.U)", "NVARCHAR(20) COLLATE Japanese_CI_AS")]
    public void Silent_WhenEngineScoresByCharactersOrSingleByte(string call, string columnType)
    {
        var sql = $"""
            CREATE TABLE dbo.T (U {columnType} NOT NULL);
            SELECT {call} FROM dbo.T AS t;
            """;

        Assert.Empty(Scan(sql));
    }
}
