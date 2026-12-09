using SilentScan.Core.Predicates;
using SilentScan.Tests.Support;

namespace SilentScan.Tests.Predicates;

[Trait("Category", "Oracle")]
[Trait("Rule", FindingRuleIds.WriteLossUnicodeReplacementRuleId)]
public sealed class NarrowOnlyBuiltinUnicodeArgumentOracleTests : OracleTestFixture
{
    protected override string Ddl => "CREATE TABLE dbo.Holder (Id INT NOT NULL);";

    [Theory]
    [InlineData("NVARCHAR(10)", true)]
    [InlineData("VARCHAR(10)", false)]
    public async Task Ascii_OfAUnicodeArgument_IsReportedBecauseTheCharacterIsReplaced(string type, bool replaced)
    {
        Assert.Equal(63, await ScalarAsync<int>("SELECT ASCII(NCHAR(26085));"));

        var report = await EngineAuthoritativeScan.ScanOnAsync(
            $"CREATE PROCEDURE dbo.P @v {type} AS BEGIN SELECT ASCII(@v); END\nGO\n", Options, null);

        Assert.Equal(replaced, report.FindingsByRuleId.Values.SelectMany(group => group)
            .OfType<WriteLossFinding>()
            .Any(finding => finding.Kind == WriteLossKind.UnicodeToNonUnicodeReplacement));
    }
}
