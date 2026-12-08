using Microsoft.Data.SqlClient;
using SilentScan.Tests.Support;

namespace SilentScan.Tests.Predicates;

[Trait("Category", "Oracle")]
public sealed class DistinctFromSeekOracleTests : OracleTestFixture
{
    protected override string Ddl => """
        CREATE TABLE dbo.Items (Id INT NOT NULL PRIMARY KEY, Code VARCHAR(20) NOT NULL, Payload CHAR(200) NOT NULL);
        CREATE INDEX IX_Items_Code ON dbo.Items (Code);
        """;

    [Theory]
    [InlineData("UPPER(Code) IS NOT DISTINCT FROM @v", "VARCHAR(20)", false, true)]
    [InlineData("Code IS NOT DISTINCT FROM @v", "NVARCHAR(20)", false, true)]
    [InlineData("Code IS NOT DISTINCT FROM @v", "VARCHAR(20)", true, false)]
    [InlineData("UPPER(Code) IS DISTINCT FROM @v", "VARCHAR(20)", false, false)]
    public async Task NullSafeEquality_IsJudgedLikeEquality(string predicate, string variableType, bool seekShaped, bool reported)
    {
        var statement = $"SELECT Id FROM dbo.Items WHERE {predicate};";

        var report = await EngineAuthoritativeScan.ScanOnAsync(
            Ddl + $"\nGO\nCREATE PROCEDURE dbo.P @v {variableType} AS BEGIN {statement} END\nGO\n", Options, null);
        Assert.Equal(reported, report.FindingsByRuleId.Values.SelectMany(group => group).Any());

        await using var connection = new SqlConnection(Options.BuildConnectionString(DatabaseName));
        await connection.OpenAsync();
        await using var on = new SqlCommand("SET SHOWPLAN_XML ON;", connection);
        await on.ExecuteNonQueryAsync();
        await using var explain = new SqlCommand($"DECLARE @v {variableType} = 'a';\n{statement}", connection);
        var plan = (string)(await explain.ExecuteScalarAsync())!;
        if (seekShaped)
        {
            Assert.Contains("PhysicalOp=\"Index Seek\"", plan);
        }
        else
        {
            Assert.DoesNotContain("PhysicalOp=\"Index Seek\"", plan);
        }
    }
}
