using SilentScan.Core.Catalog;
using SilentScan.Core.Parsing;
using SilentScan.Core.Predicates;
using SilentScan.Core.Rules;
using SilentScan.Tests.Support;

namespace SilentScan.Tests.Predicates;

[Trait("Category", "Oracle")]
[Trait("Rule", FindingRuleIds.ControlFlowRiskEomonthNullMonthAsZeroRuleId)]
[Trait("Rule", FindingRuleIds.ControlFlowRiskCollateCodePageCorruptionRuleId)]
[Trait("Rule", FindingRuleIds.ControlFlowRiskStringLiteralBackslashNewlineContinuationRuleId)]
[Trait("Rule", FindingRuleIds.ControlFlowRiskMoneyLiteralRoundingRuleId)]
[Trait("Rule", FindingRuleIds.ControlFlowRiskLikeOnNonStringStyleZeroRuleId)]
[Trait("Rule", FindingRuleIds.ControlFlowRiskRepeatedNextValueForSameSequenceRuleId)]
[Trait("Rule", FindingRuleIds.ControlFlowRiskRaiserrorLowSeverityLeavesErrorZeroRuleId)]
[Trait("Rule", FindingRuleIds.ControlFlowRiskBuiltinIntArgTruncatedRuleId)]
[Trait("Rule", FindingRuleIds.ControlFlowRiskMultipleDistinctAggregatesRereadRuleId)]
[Trait("Rule", FindingRuleIds.ControlFlowRiskRepeatedScalarSubqueryOrExistsRuleId)]
[Trait("Rule", FindingRuleIds.ControlFlowRiskUniqueKeyUpdateWideSpoolRuleId)]
[Trait("Rule", FindingRuleIds.ControlFlowRiskDdmPersistedByInsertOrSelectIntoRuleId)]
[Trait("Rule", FindingRuleIds.ControlFlowRiskRlsBlockPredicateBypassedByInsteadOfTriggerRuleId)]
[Trait("Rule", FindingRuleIds.ControlFlowRiskRlsFilterPredicateSilentDmlNoopRuleId)]
public sealed class Batch6RemainingRulesOracleTests : OracleTestFixture
{
    protected override string Ddl => """
        CREATE TABLE dbo.Items (SortKey INT NOT NULL PRIMARY KEY, Payload INT NOT NULL);
        CREATE SEQUENCE dbo.Seq1 AS INT START WITH 1 INCREMENT BY 1;
        """;

    [Fact]
    public async Task EomonthNull_MoneyRounding_LikeStyleZero_Raiserror_Sequence_And_BuiltinIntTrunc_VerifyOnSqlServer()
    {
        const string sql = """
            SELECT EOMONTH('2026-03-15', NULL) AS Eo,
                   $1.23456 AS Mon,
                   LEFT('abcdef', 2.9) AS Lft;
            SELECT NEXT VALUE FOR dbo.Seq1 AS A, NEXT VALUE FOR dbo.Seq1 AS B;
            DECLARE @d DATETIME = '2026-03-15';
            SELECT CASE WHEN @d LIKE '2026%' THEN 1 ELSE 0 END AS LikeMatch;
            RAISERROR('Warn', 10, 1);
            SELECT @@ERROR AS ErrAfterLowSev;
            """;

        var findings = ScanSql(sql);
        Assert.Contains(findings, f => f.Kind == ControlFlowRiskFindingKind.EomonthNullMonthAsZero);
        Assert.Contains(findings, f => f.Kind == ControlFlowRiskFindingKind.MoneyLiteralRounding);
        Assert.Contains(findings, f => f.Kind == ControlFlowRiskFindingKind.BuiltinIntArgTruncated);
        Assert.Contains(findings, f => f.Kind == ControlFlowRiskFindingKind.RepeatedNextValueForSameSequence);
        Assert.Contains(findings, f => f.Kind == ControlFlowRiskFindingKind.LikeOnNonStringStyleZero);
        Assert.Contains(findings, f => f.Kind == ControlFlowRiskFindingKind.RaiserrorLowSeverityLeavesErrorZero);

        Assert.Equal("2026-03-31", await ScalarAsync<string>("SELECT CONVERT(VARCHAR(10), EOMONTH('2026-03-15', NULL), 120);"));
        Assert.Equal(1.23460m, await ScalarAsync<decimal>("SELECT CAST($1.23456 AS DECIMAL(10, 5));"));
        Assert.Equal("ab", await ScalarAsync<string>("SELECT LEFT('abcdef', 2.9);"));
        Assert.Equal(0, await ScalarAsync<int>("SELECT NEXT VALUE FOR dbo.Seq1 - NEXT VALUE FOR dbo.Seq1;"));
        Assert.Equal(0, await ScalarAsync<int>("RAISERROR('Warn', 10, 1); SELECT @@ERROR;"));
    }

    private IReadOnlyList<ControlFlowRiskFinding> ScanSql(string sql)
    {
        var ddlParsed = SqlScriptParser.ParseText("ddl.sql", Ddl);
        var queryParsed = SqlScriptParser.ParseText("query.sql", sql);
        var catalog = CatalogBuilder.Build([ddlParsed, queryParsed]);
        return ControlFlowRiskScanner.Scan(queryParsed, catalog);
    }
}
