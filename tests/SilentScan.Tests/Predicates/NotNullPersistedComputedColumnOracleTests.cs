using SilentScan.Core.Catalog;
using SilentScan.Core.Parsing;
using SilentScan.Core.Predicates;
using SilentScan.Tests.Support;
using SilentScan.Verify;
using SilentScan.Verify.Catalog;

namespace SilentScan.Tests.Predicates;

public abstract class NotNullPersistedComputedColumnOracleTests : OracleTestFixture
{
    protected override string Ddl => """
        CREATE TABLE dbo.T (I INT NOT NULL, C AS (I + 1) PERSISTED NOT NULL, P INT NOT NULL);
        GO
        CREATE TABLE dbo.U (I INT NOT NULL);
        GO
        INSERT INTO dbo.T (I, P) VALUES (1, 1), (2, 2);
        INSERT INTO dbo.U (I) VALUES (1), (2);
        GO
        """;

    [Fact]
    [Trait("Category", "Oracle")]
    [Trait("Rule", FindingRuleIds.NotNullPredicateContradictionRuleId)]
    public async Task PersistedComputedNotNullColumn_IsNotFoldedToAConstantScanByTheEngine_SoTheScannerStaysSilentOnIt()
    {
        var plainPlan = await PlanInSessionAsync(string.Empty, "SELECT I FROM dbo.T WHERE P IS NULL;");
        var computedPlan = await PlanInSessionAsync(string.Empty, "SELECT I FROM dbo.T WHERE C IS NULL;");
        Assert.True(ShowPlan.HasPhysicalOp(plainPlan, "Constant Scan"));
        Assert.False(ShowPlan.HasPhysicalOp(computedPlan, "Constant Scan"));
        Assert.Empty(await RowsAsync("SELECT I FROM dbo.T WHERE P IS NULL;"));
        Assert.Empty(await RowsAsync("SELECT I FROM dbo.T WHERE C IS NULL;"));

        var catalog = await new LiveCatalogReader(Options.BuildConnectionString(DatabaseName)).ReadAsync();
        var columns = new List<string>();
        foreach (var column in new[] { "P", "C" })
        {
            var parsed = SqlScriptParser.ParseText("adhoc.sql", $"SELECT I FROM dbo.T WHERE {column} IS NULL;", true, catalog.CompatibilityLevel);
            columns.AddRange(CheckConstraintPredicateContradictionScanner.Scan(parsed, catalog)
                .Where(finding => finding.Kind == CheckConstraintPredicateContradictionKind.NotNullConstraint)
                .Select(finding => finding.ColumnName));
        }

        Assert.Contains("P", columns, StringComparer.OrdinalIgnoreCase);
        Assert.DoesNotContain("C", columns, StringComparer.OrdinalIgnoreCase);
    }
}

[Trait("Category", "Oracle")]
public sealed class NotNullPersistedComputedColumnOnDefaultInstanceOracleTests : NotNullPersistedComputedColumnOracleTests;

[Trait("Category", "Oracle")]
public sealed class NotNullPersistedComputedColumnOnLatestInstanceOracleTests : NotNullPersistedComputedColumnOracleTests
{
    protected override SqlServerOptions Options => SqlServerOptions.LocalDockerLatest;
}
