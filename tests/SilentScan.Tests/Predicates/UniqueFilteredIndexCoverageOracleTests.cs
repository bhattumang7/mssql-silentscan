using Microsoft.Data.SqlClient;
using SilentScan.Core.Catalog;
using SilentScan.Core.Parsing;
using SilentScan.Core.Predicates;
using SilentScan.Tests.Support;

namespace SilentScan.Tests.Predicates;

[Trait("Category", "Oracle")]
[Trait("Rule", FindingRuleIds.IndexDesignFilterColumnNotInIndexRuleId)]
public sealed class UniqueFilteredIndexCoverageOracleTests : OracleTestFixture
{
    private const string TableDdl = "CREATE TABLE dbo.T (Id INT NOT NULL PRIMARY KEY, Code INT NOT NULL, Deleted INT NULL);";

    private const string UniqueIndex = "CREATE UNIQUE INDEX UX_T_Code ON dbo.T (Code) WHERE Deleted IS NULL;";

    protected override string Ddl => $"{TableDdl}\nGO\n{UniqueIndex}";

    [Fact]
    public async Task AUniqueFilteredIndexEnforcesItsFilteredKey_ScannerStaysSilent()
    {
        var violation = await Assert.ThrowsAsync<SqlException>(() => ExecuteAsync("INSERT dbo.T VALUES (1, 7, NULL), (2, 7, NULL);"));
        Assert.Equal(2601, violation.Number);

        var parsed = SqlScriptParser.ParseText("test.sql", $"{TableDdl}\nGO\n{UniqueIndex}");

        Assert.DoesNotContain(IndexDesignScanner.Scan(CatalogBuilder.Build([parsed])), f => f.Kind == IndexDesignFindingKind.FilterColumnNotInIndex);
    }
}
