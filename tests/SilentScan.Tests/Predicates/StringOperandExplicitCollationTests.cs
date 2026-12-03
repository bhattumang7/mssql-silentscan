using SilentScan.Core.Catalog;
using SilentScan.Core.Lineage;
using SilentScan.Core.Parsing;
using SilentScan.Core.Predicates;
using SilentScan.Core.Rules;

namespace SilentScan.Tests.Predicates;

public sealed class StringOperandExplicitCollationTests
{
    private static bool ForcesAScan(string columnType, string columnCollation, string operandType, string operandCollation) =>
        VerdictsOf(columnType, columnCollation, operandType, operandCollation).Contains(Verdict.ScanForced);

    [Theory]
    [InlineData("NVARCHAR(20)", "Latin1_General_CI_AI", "NVARCHAR(20)", "Latin1_General_CS_AS", false)]
    [InlineData("NVARCHAR(20)", "Latin1_General_CI_AI", "NVARCHAR(20)", "Latin1_General_CS_AS_KS_WS", false)]
    [InlineData("VARCHAR(10)", "Latin1_General_100_BIN2", "NVARCHAR(10)", "Japanese_Unicode_BIN2", true)]
    public void AnExplicitCollationThatKeepsTheSeek_IsReportedAsADynamicRangeSeekOnlyWhenTheColumnWidens(
        string columnType, string columnCollation, string operandType, string operandCollation, bool reportsRangeSeek)
    {
        var verdicts = VerdictsOf(columnType, columnCollation, operandType, operandCollation);

        Assert.Equal(reportsRangeSeek, verdicts.Contains(Verdict.RangeSeek));
        Assert.DoesNotContain(Verdict.ScanForced, verdicts);
        Assert.DoesNotContain(Verdict.OperandClash, verdicts);
    }

    private static List<Verdict> VerdictsOf(string columnType, string columnCollation, string operandType, string operandCollation)
    {
        var sql = $"""
            CREATE TABLE dbo.T (Id INT NOT NULL PRIMARY KEY, C {columnType} COLLATE {columnCollation} NOT NULL);
            GO
            CREATE INDEX IX_T_C ON dbo.T (C);
            GO
            CREATE PROCEDURE dbo.P @p {operandType} AS SELECT Id FROM dbo.T WHERE C = @p COLLATE {operandCollation};
            """;
        var result = SqlScriptParser.ParseText("test.sql", sql);
        Assert.False(result.HasErrors, string.Join("; ", result.Errors.Select(e => e.Message)));
        var catalog = CatalogBuilder.Build([result]);
        return [.. TypedPredicateExtractor.Extract(result, catalog, LineageResolver.Resolve(catalog, [result])).TypedFindings
            .Select(finding => finding.Verdict)];
    }

    [Theory]
    [InlineData("VARCHAR(10)", "Latin1_General_100_CI_AS", "NVARCHAR(10)", "Latin1_General_100_CS_AS", true)]
    [InlineData("VARCHAR(10)", "Latin1_General_100_CI_AS", "VARCHAR(10)", "Latin1_General_100_CS_AS", true)]
    [InlineData("CHAR(10)", "SQL_Latin1_General_CP1_CI_AS", "NCHAR(10)", "Latin1_General_100_CI_AS", true)]
    [InlineData("VARCHAR(10)", "Latin1_General_100_BIN2", "NVARCHAR(10)", "Latin1_General_100_CI_AS", true)]
    [InlineData("VARCHAR(10)", "Latin1_General_100_BIN2", "NVARCHAR(10)", "Latin1_General_BIN", true)]
    [InlineData("VARCHAR(10)", "Latin1_General_100_BIN2", "NVARCHAR(10)", "Japanese_Unicode_BIN2", false)]
    [InlineData("VARCHAR(10)", "Latin1_General_100_BIN2", "NVARCHAR(5)", "Japanese_Unicode_BIN2", false)]
    public void AnExplicitCollationOnTheOtherSide_ForcesAScanUnlessTheEngineCanStillSeekThroughTheConversion(
        string columnType, string columnCollation, string operandType, string operandCollation, bool forcesAScan)
    {
        Assert.Equal(forcesAScan, ForcesAScan(columnType, columnCollation, operandType, operandCollation));
    }
}
