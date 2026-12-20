using Microsoft.Data.SqlClient;
using SilentScan.Core.Catalog;
using SilentScan.Core.Lineage;
using SilentScan.Core.Parsing;
using SilentScan.Core.Predicates;
using SilentScan.Core.Rules;
using SilentScan.Tests.Support;
using SilentScan.Verify;
using SilentScan.Verify.Oracle;

namespace SilentScan.Tests.Predicates;

[Trait("Category", "Oracle")]
[Trait("Rule", FindingRuleIds.Tier1CastOrConvertOnColumnRuleId)]
public sealed class JsonIndexCastSeekOracleTests : OracleTestFixture
{
    private const string Schema = """
        CREATE TABLE dbo.J (Id INT NOT NULL PRIMARY KEY CLUSTERED, D JSON NOT NULL);
        GO
        CREATE JSON INDEX IXJ ON dbo.J (D) FOR ('$.a');
        GO
        """;

    protected override SqlServerOptions Options => SqlServerOptions.LocalDockerLatest;

    protected override string Ddl => Schema;

    [Theory]
    [InlineData("CAST(JSON_VALUE(D, '$.a') AS INT) = 5", true)]
    [InlineData("CAST(JSON_VALUE(D, '$.a') AS BIGINT) > 5", true)]
    [InlineData("CONVERT(INT, JSON_VALUE(D, '$.a')) <= 5", true)]
    [InlineData("TRY_CAST(JSON_VALUE(D, '$.a') AS INT) BETWEEN 1 AND 5", true)]
    [InlineData("CAST(JSON_VALUE(D, '$.a') AS INT) IN (1, 2)", true)]
    [InlineData("CAST(JSON_VALUE(D, '$.a') AS INT) <> 5", false)]
    [InlineData("CAST(JSON_VALUE(D, '$.b') AS INT) = 5", false)]
    [InlineData("CAST(JSON_VALUE(D, '$.a') AS INT) = 5 OR CAST(JSON_VALUE(D, '$.a') AS INT) = 7", true)]
    [InlineData("Id > 0 AND (CAST(JSON_VALUE(D, '$.a') AS INT) = 5 OR CAST(JSON_VALUE(D, '$.a') AS INT) IN (7, 8))", true)]
    [InlineData("CAST(JSON_VALUE(D, '$.a') AS INT) = 5 OR Id = 9", false)]
    [InlineData("CAST(JSON_VALUE(D, '$.a') AS INT) = 5 OR CAST(JSON_VALUE(D, '$.a') AS INT) = Id", false)]
    [InlineData("(CAST(JSON_VALUE(D, '$.a') AS INT) = 5 AND Id > 0) OR CAST(JSON_VALUE(D, '$.a') AS INT) = 7", false)]
    public async Task CastOverAnIndexedJsonPathIsReportedOnlyWhenTheIndexCannotSeekIt(string predicate, bool seekable)
    {
        var sql = $"SELECT Id FROM dbo.J WHERE {predicate};";
        var parsed = SqlScriptParser.ParseText("json_cast.sql", $"{Schema}\n{sql}");
        Assert.False(parsed.HasErrors);
        var catalog = CatalogBuilder.Build([parsed]);
        var findings = NonSargablePredicateScanner.Scan(parsed, catalog, LineageResolver.Resolve(catalog, [parsed]));

        Assert.Equal(!seekable, findings.Any(f => f.Kind == SargabilityFindingKind.CastOrConvertOnColumn));

        var hinted = sql.Replace("FROM dbo.J", "FROM dbo.J WITH (INDEX (IXJ), FORCESEEK)", StringComparison.Ordinal);
        var capture = new PlanXmlCapture(Options);
        if (seekable)
        {
            Assert.Contains("IndexKind=\"Json\"", await capture.CaptureAsync(DatabaseName, hinted), StringComparison.Ordinal);
        }
        else
        {
            var error = await Assert.ThrowsAsync<SqlException>(() => capture.CaptureAsync(DatabaseName, hinted));
            Assert.Equal(8622, error.Number);
        }
    }
}
