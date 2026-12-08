using System.Xml.Linq;
using Microsoft.Data.SqlClient;
using SilentScan.Core.Predicates;
using SilentScan.Tests.Support;
using SilentScan.Verify;

namespace SilentScan.Tests.Predicates;

[Trait("Category", "Oracle")]
[Trait("Rule", FindingRuleIds.VerdictScanForcedRuleId)]
public sealed class DatabaseDefaultCollateClauseOracleTests : OracleTestFixture
{
    protected override string Ddl => """
        CREATE TABLE dbo.Names (Id INT NOT NULL PRIMARY KEY, Matching VARCHAR(50) NOT NULL, Other VARCHAR(50) COLLATE Latin1_General_100_BIN2 NOT NULL,
            INDEX IX_Matching (Matching), INDEX IX_Other (Other));
        GO
        """;

    [Theory]
    [InlineData("Matching", "DATABASE_DEFAULT", true)]
    [InlineData("Matching", "CATALOG_DEFAULT", true)]
    [InlineData("Other", "DATABASE_DEFAULT", false)]
    public async Task CollateDefaultClause_IsReadAsTheDatabaseCollation(string column, string clause, bool seeks)
    {
        var statement = $"SELECT Id FROM dbo.Names WHERE {column} = @v COLLATE {clause};";
        var procedure = $"CREATE PROCEDURE dbo.Find @v VARCHAR(50) AS {statement}";

        await using var connection = new SqlConnection(Options.BuildConnectionString(DatabaseName));
        await connection.OpenAsync();
        await using (var create = new SqlCommand(procedure, connection))
        {
            await create.ExecuteNonQueryAsync();
        }

        await using (var on = new SqlCommand("SET SHOWPLAN_XML ON;", connection))
        {
            await on.ExecuteNonQueryAsync();
        }

        await using var plan = new SqlCommand("EXEC dbo.Find 'a';", connection);
        var xml = (string)(await plan.ExecuteScalarAsync())!;
        var usesSeek = XDocument.Parse(xml).Descendants().Any(e => (string?)e.Attribute("PhysicalOp") == "Index Seek");

        var report = await EngineAuthoritativeScan.ScanOnAsync(Ddl + "\n" + procedure + "\nGO\n", Options, null);
        var findings = report.FindingsByRuleId.Values.SelectMany(group => group).Where(f => f.Location.SourcePath.Contains("Find", StringComparison.Ordinal));

        Assert.Equal(seeks, usesSeek);
        Assert.Equal(seeks, !findings.Any());
    }
}
