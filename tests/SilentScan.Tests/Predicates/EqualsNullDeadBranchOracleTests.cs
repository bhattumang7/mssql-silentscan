using SilentScan.Core.Catalog;
using SilentScan.Core.Parsing;
using SilentScan.Core.Predicates;
using SilentScan.Tests.Support;

namespace SilentScan.Tests.Predicates;

[Trait("Category", "Oracle")]
[Trait("Rule", FindingRuleIds.DeprecatedSyntaxEqualsNullComparisonRuleId)]
public sealed class EqualsNullDeadBranchOracleTests : OracleTestFixture
{
    private const string TableDdl = "CREATE TABLE dbo.T (Id INT NOT NULL PRIMARY KEY, Required INT NOT NULL, Optional INT NULL);";

    protected override string Ddl => TableDdl;

    protected override Task SeedAsync() => ExecuteAsync("INSERT dbo.T VALUES (1, 1, NULL), (2, 2, 5);");

    [Theory]
    [InlineData("Required = 1 OR Required = NULL", "Required = 1 OR Required IS NULL", false)]
    [InlineData("Optional = 5 OR Optional = NULL", "Optional = 5 OR Optional IS NULL", true)]
    [InlineData("Required = NULL", "Required IS NULL", true)]
    public async Task AnEqualsNullArmIsReportedExceptWhereTheColumnCannotBeNullBesideAnotherArm(string written, string intended, bool reported)
    {
        var count = await ScalarAsync<int>($"SELECT COUNT(*) FROM dbo.T WHERE {written};");
        var intendedCount = await ScalarAsync<int>($"SELECT COUNT(*) FROM dbo.T WHERE {intended};");
        if (!reported)
        {
            Assert.Equal(intendedCount, count);
        }

        var parsed = SqlScriptParser.ParseText("test.sql", $"{TableDdl}\nGO\nCREATE PROCEDURE dbo.P AS SELECT Id FROM dbo.T WHERE {written};");
        var findings = DeprecatedSyntaxScanner.Scan(parsed, CatalogBuilder.Build([parsed]))
            .Where(f => f.Kind == DeprecatedSyntaxFindingKind.EqualsNullComparison);

        Assert.Equal(reported, findings.Any());
    }
}
