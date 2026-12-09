using System.Xml.Linq;
using SilentScan.Core.Predicates;
using SilentScan.Tests.Support;

namespace SilentScan.Tests.Predicates;

[Trait("Category", "Oracle")]
public sealed class MaxCastSeekOracleTests : OracleTestFixture
{
    protected override string Ddl => """
        CREATE TABLE dbo.T (V VARCHAR(40) NOT NULL, C CHAR(40) NOT NULL, N NVARCHAR(40) NOT NULL, B VARBINARY(40) NOT NULL, P CHAR(100) NOT NULL);
        CREATE CLUSTERED INDEX CX ON dbo.T (P);
        CREATE INDEX IX ON dbo.T (V);
        CREATE INDEX IC ON dbo.T (C);
        CREATE INDEX IW ON dbo.T (N);
        CREATE INDEX IB ON dbo.T (B);
        """;

    [Theory]
    [InlineData("CAST(V AS VARCHAR(MAX)) = @m", true)]
    [InlineData("@m = CAST(V AS VARCHAR(MAX))", true)]
    [InlineData("CONVERT(VARCHAR(MAX), V) > @m", true)]
    [InlineData("CAST(V AS VARCHAR(MAX)) IN (@m)", true)]
    [InlineData("CAST(N AS NVARCHAR(MAX)) = @m", true)]
    [InlineData("CAST(C AS VARCHAR(MAX)) = @m", true)]
    [InlineData("CAST(B AS VARBINARY(MAX)) = @bm", true)]
    [InlineData("CAST(V AS VARCHAR(MAX)) = @s", false)]
    [InlineData("CAST(V AS NVARCHAR(MAX)) = @m", false)]
    [InlineData("CAST(V AS VARCHAR(MAX)) = @nm", false)]
    [InlineData("CAST(V AS VARCHAR(100)) = @m", false)]
    [InlineData("CAST(B AS VARBINARY(MAX)) = @bs", false)]
    public async Task ConversionToMax_IsReportedOnlyWhenItLosesTheSeek(string predicate, bool seeks)
    {
        var plan = await PlanInSessionAsync(string.Empty, $"DECLARE @m VARCHAR(MAX) = 'a', @s VARCHAR(40) = 'a', @nm NVARCHAR(MAX) = N'a', @bm VARBINARY(MAX) = 0x01, @bs VARBINARY(40) = 0x01; SELECT 1 FROM dbo.T WHERE {predicate};");
        Assert.Equal(seeks, plan.Descendants().Any(element => (string?)element.Attribute("PhysicalOp") == "Index Seek"));

        var report = await EngineAuthoritativeScan.ScanOnAsync(
            Ddl + $"\nGO\nCREATE PROCEDURE dbo.Q @m VARCHAR(MAX), @s VARCHAR(40), @nm NVARCHAR(MAX), @bm VARBINARY(MAX), @bs VARBINARY(40) AS BEGIN SELECT 1 FROM dbo.T WHERE {predicate}; END\nGO\n", Options, null);

        Assert.Equal(!seeks, report.FindingsByRuleId.Values.SelectMany(group => group).OfType<SargabilityFinding>().Any());
    }
}
