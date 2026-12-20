using SilentScan.Core.Predicates;
using SilentScan.Tests.Support;

namespace SilentScan.Tests.Predicates;

[Trait("Category", "Oracle")]
[Trait("Rule", FindingRuleIds.WriteLossUnicodeReplacementRuleId)]
public sealed class NarrowOnlyBuiltinUnicodeArgumentOracleTests : OracleTestFixture
{
    protected override string Ddl => "CREATE TABLE dbo.Holder (Id INT NOT NULL);";

    [Theory]
    [InlineData("DIFFERENCE(@v, 'xyz')", "SELECT DIFFERENCE(N'Ωabc', N'Ψxyz');", 0)]
    [InlineData("ISNUMERIC(@v)", "SELECT ISNUMERIC(N'₩1');", 0)]
    public async Task OtherNarrowOnlyBuiltins_OfAUnicodeArgument_AreReportedBecauseTheCharacterIsReplaced(string call, string probe, int result)
    {
        Assert.Equal(result, await ScalarAsync<int>(probe));

        var report = await EngineAuthoritativeScan.ScanOnAsync(
            $"CREATE PROCEDURE dbo.P @v NVARCHAR(10) AS BEGIN SELECT {call}; END\nGO\n", Options, null);

        Assert.Contains(report.FindingsByRuleId.Values.SelectMany(group => group)
            .OfType<WriteLossFinding>(), finding => finding.Kind == WriteLossKind.UnicodeToNonUnicodeReplacement);
    }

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
