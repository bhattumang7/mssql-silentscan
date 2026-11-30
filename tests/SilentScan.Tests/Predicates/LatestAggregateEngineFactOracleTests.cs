using Microsoft.Data.SqlClient;
using SilentScan.Core.Predicates;
using SilentScan.Tests.Support;
using SilentScan.Verify;

namespace SilentScan.Tests.Predicates;

[Trait("Category", "Oracle")]
public sealed class LatestAggregateEngineFactOracleTests : OracleTestFixture
{
    protected override SqlServerOptions Options => SqlServerOptions.LocalDockerLatest;

    protected override string Ddl => """
        CREATE TABLE dbo.Factors (Id INT NOT NULL, Reversed INT NOT NULL, F FLOAT NOT NULL, I INT NOT NULL);
        GO
        INSERT INTO dbo.Factors (Id, Reversed, F, I)
        SELECT s.value, 20001 - s.value,
               CASE WHEN s.value % 2 = 0 THEN 1.0E0 + (s.value % 97) * 1.0E-3 / 7.0E0
                    ELSE 1.0001E0 / (1.0E0 + (s.value % 97) * 1.0E-3 / 7.0E0) END,
               CASE WHEN s.value <= 20 THEN 2 ELSE 1 END
        FROM GENERATE_SERIES(1, 20000) AS s;
        GO
        CREATE UNIQUE INDEX IX_Factors_Id ON dbo.Factors (Id) INCLUDE (F, I);
        GO
        CREATE UNIQUE INDEX IX_Factors_Reversed ON dbo.Factors (Reversed) INCLUDE (F, I);
        GO
        """;

    [Theory]
    [Trait("Rule", FindingRuleIds.BareTopNoOrderByRuleId)]
    [InlineData("STRING_AGG(CAST(I AS VARCHAR(MAX)), ',')")]
    [InlineData("CHECKSUM_AGG(I)")]
    [InlineData("APPROX_COUNT_DISTINCT(I)")]
    [InlineData("PRODUCT(I)")]
    [InlineData("JSON_ARRAYAGG(I)")]
    [InlineData("JSON_OBJECTAGG(CAST(Id AS VARCHAR(10)):I)")]
    public async Task AnAggregateWithoutGroupByReturnsOneRowSoTopHasNothingToChoose(string aggregate)
    {
        Assert.Equal(1, await ScalarAsync<int>($"SELECT COUNT(*) FROM (SELECT TOP (5) {aggregate} AS x FROM dbo.Factors WHERE Id <= 30) AS q;"));
        Assert.Equal(5, await ScalarAsync<int>($"SELECT COUNT(*) FROM (SELECT TOP (5) {aggregate} AS x FROM dbo.Factors WHERE Id <= 30 GROUP BY Reversed) AS q;"));
    }

    [Theory]
    [Trait("Rule", FindingRuleIds.Tier1FunctionWrappedColumnRuleId)]
    [InlineData("PRODUCT(I) > 5")]
    [InlineData("JSON_ARRAYAGG(I) IS NOT NULL")]
    [InlineData("JSON_OBJECTAGG('k':I) IS NOT NULL")]
    [InlineData("APPROX_PERCENTILE_CONT(0.5) WITHIN GROUP (ORDER BY I) > 5")]
    public async Task AnAggregatePredicateCannotBeAppliedToARowSoThereIsNoColumnToUnwrap(string predicate)
    {
        var error = await Assert.ThrowsAsync<SqlException>(() => ExecuteAsync($"SELECT Id FROM dbo.Factors WHERE {predicate};"));

        Assert.Equal(147, error.Number);
        await ExecuteAsync("SELECT Id FROM dbo.Factors WHERE ABS(I) > 5;");
    }

    [Fact]
    [Trait("Rule", FindingRuleIds.FloatOrderDependentAggregateRuleId)]
    public async Task ProductOverFloatChangesWithTheOrderRowsArriveIn()
    {
        var forward = await ProductBitsAsync("F", "IX_Factors_Id");
        var backward = await ProductBitsAsync("F", "IX_Factors_Reversed");

        Assert.NotEqual(forward, backward);
        Assert.Equal(await ProductBitsAsync("I", "IX_Factors_Id"), await ProductBitsAsync("I", "IX_Factors_Reversed"));
    }

    private async Task<string> ProductBitsAsync(string column, string index)
    {
        var bits = await ScalarAsync<byte[]>($"SELECT CAST(PRODUCT({column}) AS VARBINARY(8)) FROM dbo.Factors WITH (INDEX({index})) OPTION (MAXDOP 1);");
        return Convert.ToHexString(bits!);
    }
}
