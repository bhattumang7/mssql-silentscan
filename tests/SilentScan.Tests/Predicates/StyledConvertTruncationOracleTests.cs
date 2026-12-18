using SilentScan.Core.Predicates;
using SilentScan.Tests.Support;

namespace SilentScan.Tests.Predicates;

[Trait("Category", "Oracle")]
[Trait("Rule", FindingRuleIds.WriteLossLengthTruncationRuleId)]
public sealed class StyledConvertTruncationOracleTests : OracleTestFixture
{
    protected override string Ddl => """
        CREATE TABLE dbo.T (
            Bin VARBINARY(6) NOT NULL,
            Dt DATETIME NOT NULL
        );
        INSERT INTO dbo.T VALUES (0x010203040506, '2024-01-15 10:20:30.123');
        GO
        """;

    [Theory]
    [InlineData("CONVERT(NVARCHAR(10), Bin, 1)", true, "0x01020304")]
    [InlineData("CONVERT(NVARCHAR(14), Bin, 1)", false, "0x010203040506")]
    [InlineData("CONVERT(NVARCHAR(10), Bin, 2)", true, "0102030405")]
    [InlineData("CONVERT(NVARCHAR(12), Bin, 2)", false, "010203040506")]
    [InlineData("CONVERT(VARCHAR(20), Dt, 121)", true, "2024-01-15 10:20:30.")]
    [InlineData("CONVERT(VARCHAR(23), Dt, 121)", false, "2024-01-15 10:20:30.123")]
    [InlineData("CONVERT(VARCHAR(20), Dt, 113)", true, "15 Jan 2024 10:20:30")]
    [InlineData("CONVERT(VARCHAR(24), Dt, 113)", false, "15 Jan 2024 10:20:30:123")]
    public async Task StyledConvert_TruncatesSilently_WhenTargetIsShorterThanFormattedOutput(
        string expr, bool expectedFinding, string expectedOutput)
    {
        var actual = await ScalarAsync<string>($"SELECT {expr} FROM dbo.T;");
        Assert.Equal(expectedOutput, actual);

        var moduleSql = $"{Ddl}\nGO\nCREATE PROCEDURE dbo.P AS BEGIN SELECT {expr} FROM dbo.T; END\nGO\n";
        var report = await EngineAuthoritativeScan.ScanOnAsync(moduleSql, Options, null);
        Assert.Equal(expectedFinding, report.FindingsByRuleId.Values.SelectMany(g => g)
            .OfType<WriteLossFinding>()
            .Any(f => f.Kind == WriteLossKind.LengthTruncation));
    }
}
