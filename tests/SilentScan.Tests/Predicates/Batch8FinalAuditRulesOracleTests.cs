using SilentScan.Core.Catalog;
using SilentScan.Core.Parsing;
using SilentScan.Core.Predicates;
using SilentScan.Core.Rules;
using SilentScan.Tests.Support;

namespace SilentScan.Tests.Predicates;

[Trait("Category", "Oracle")]
[Trait("Rule", FindingRuleIds.ControlFlowRiskDecompressEmptyBinaryNoErrorRuleId)]
[Trait("Rule", FindingRuleIds.ControlFlowRiskSetBitBinaryCoercesInvalidBitRuleId)]
[Trait("Rule", FindingRuleIds.ControlFlowRiskRoundNullFunctionIgnoredRuleId)]
[Trait("Rule", FindingRuleIds.ControlFlowRiskRegexpInstrNullReturnOptionIgnoredRuleId)]
[Trait("Rule", FindingRuleIds.ControlFlowRiskBase64EncodeNullUrlSafeIgnoredRuleId)]
[Trait("Rule", FindingRuleIds.ControlFlowRiskMoneyOrDecimalAnglePrecisionLossRuleId)]
[Trait("Rule", FindingRuleIds.ControlFlowRiskChangeCaseUtf8ExpansionTruncatesToEmptyRuleId)]
[Trait("Rule", FindingRuleIds.ControlFlowRiskStuffNullReplacementDeletesCharsRuleId)]
[Trait("Rule", FindingRuleIds.ControlFlowRiskXmlSchemaFacetWarningRuleId)]
[Trait("Rule", FindingRuleIds.ControlFlowRiskVectorZeroNormSilentResultRuleId)]
[Trait("Rule", FindingRuleIds.ControlFlowRiskConvertXmlStripsDoctypeDtdRuleId)]
[Trait("Rule", FindingRuleIds.ControlFlowRiskDdmBypassedByIndexedViewNoExpandRuleId)]
[Trait("Rule", FindingRuleIds.ControlFlowRiskBinaryChecksumDropsNonComparableOrNullRuleId)]
[Trait("Rule", FindingRuleIds.ControlFlowRiskCursorDowngradedByOptionsOrTriggerRuleId)]
[Trait("Rule", FindingRuleIds.ControlFlowRiskFastForwardCursorTempdbWorktableRuleId)]
public sealed class Batch8FinalAuditRulesOracleTests : OracleTestFixture
{
    protected override string Ddl => """
        CREATE TABLE dbo.Ord (Id INT NOT NULL PRIMARY KEY, Name VARCHAR(50) NOT NULL);
        """;

    [Fact]
    public async Task SqlTsEsAndEngineBehaviors_VerifyOnSqlServer()
    {
        const string sql = """
            SELECT DATALENGTH(DECOMPRESS(0x)),
                   SET_BIT(0x01, 0, 256),
                   ROUND(1.56, 1, NULL),
                   BASE64_ENCODE(0x414243, NULL),
                   RADIANS(CAST(1 AS SMALLMONEY)),
                   STUFF('abcdef', 2, 3, NULL),
                   BINARY_CHECKSUM(1, NULL);
            """;

        var parsed = SqlScriptParser.ParseText("query.sql", sql);
        var findings = ControlFlowRiskScanner.Scan(parsed, new DatabaseCatalog());
        Assert.Contains(findings, f => f.Kind == ControlFlowRiskFindingKind.DecompressEmptyBinaryNoError);
        Assert.Contains(findings, f => f.Kind == ControlFlowRiskFindingKind.SetBitBinaryCoercesInvalidBit);
        Assert.Contains(findings, f => f.Kind == ControlFlowRiskFindingKind.RoundNullFunctionIgnored);
        Assert.Contains(findings, f => f.Kind == ControlFlowRiskFindingKind.Base64EncodeNullUrlSafeIgnored);
        Assert.Contains(findings, f => f.Kind == ControlFlowRiskFindingKind.MoneyOrDecimalAnglePrecisionLoss);
        Assert.Contains(findings, f => f.Kind == ControlFlowRiskFindingKind.StuffNullReplacementDeletesChars);
        Assert.Contains(findings, f => f.Kind == ControlFlowRiskFindingKind.BinaryChecksumDropsNonComparableOrNull);

        Assert.Equal(0, await ScalarAsync<int>("SELECT DATALENGTH(DECOMPRESS(0x));"));
        Assert.Equal(new byte[] { 0x00 }, await ScalarAsync<byte[]>("SELECT SET_BIT(0x01, 0, 256);"));
        Assert.Equal(1.60m, await ScalarAsync<decimal>("SELECT ROUND(1.56, 1, NULL);"));
        Assert.Equal(0.0175m, await ScalarAsync<decimal>("SELECT RADIANS(CAST(1 AS SMALLMONEY));"));
        Assert.Equal("aef", await ScalarAsync<string>("SELECT STUFF('abcdef', 2, 3, NULL);"));
        Assert.Equal(await ScalarAsync<int>("SELECT BINARY_CHECKSUM(1);"), await ScalarAsync<int>("SELECT BINARY_CHECKSUM(1, NULL);"));
    }
}
