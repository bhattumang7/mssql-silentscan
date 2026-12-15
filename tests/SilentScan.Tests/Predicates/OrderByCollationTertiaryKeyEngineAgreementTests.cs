using System.Xml.Linq;
using SilentScan.Core.Parsing;
using SilentScan.Core.Predicates;
using SilentScan.Core.Rules;
using SilentScan.Tests.Support;
using SilentScan.Verify;
using SilentScan.Verify.Catalog;

namespace SilentScan.Tests.Predicates;

[Trait("Category", "Oracle")]
[Trait("Rule", FindingRuleIds.OrderByCollationTertiaryKeyRuleId)]
public abstract class OrderByCollationTertiaryKeyEngineAgreementTests : OracleTestFixture
{
    private sealed record Case(string Name, string Template);

    private static readonly Case[] Cases =
    [
        new("PlainOrderBy", "SELECT G FROM dbo.{T} ORDER BY G"),
        new("TopOrderBy", "SELECT TOP (5) G FROM dbo.{T} ORDER BY G"),
        new("DescendingOrderBy", "SELECT G FROM dbo.{T} ORDER BY G DESC"),
        new("CharColumn", "SELECT F FROM dbo.{T} ORDER BY F"),
        new("NationalColumn", "SELECT N FROM dbo.{T} ORDER BY N"),
        new("Distinct", "SELECT DISTINCT G FROM dbo.{T} ORDER BY G"),
        new("NoIndexOnTheKey", "SELECT U FROM dbo.{T} ORDER BY U"),
        new("EqualityOnTheKey", "SELECT G FROM dbo.{T} WHERE G = 'x' ORDER BY G"),
        new("GroupedKey", "SELECT G, COUNT(*) FROM dbo.{T} GROUP BY G ORDER BY G"),
        new("FilterFoldedToNoRows", "SELECT G FROM dbo.{T} WHERE 1 = 0 ORDER BY G"),
        new("ClusteredKeyInSelectList", "SELECT G, Id FROM dbo.{T} ORDER BY G"),
        new("ColumnOutsideTheIndex", "SELECT Pay FROM dbo.{T} ORDER BY G"),
        new("SelectStar", "SELECT * FROM dbo.{T} ORDER BY G"),
    ];

    protected override string Ddl =>
        TableDdl("TF", "SQL_Latin1_General_Pref_CP1_CI_AS") + "\n" + TableDdl("TC", "SQL_Latin1_General_CP1_CI_AS");

    private static string TableDdl(string name, string collation) =>
        $"""
        CREATE TABLE dbo.{name}
        (
            Id INT NOT NULL PRIMARY KEY,
            G VARCHAR(20) COLLATE {collation} NOT NULL,
            H1 VARCHAR(20) COLLATE {collation} NOT NULL,
            H2 VARCHAR(20) COLLATE {collation} NOT NULL,
            F CHAR(10) COLLATE {collation} NOT NULL,
            N NVARCHAR(20) COLLATE {collation} NOT NULL,
            U VARCHAR(20) COLLATE {collation} NOT NULL,
            Pay VARCHAR(50) NOT NULL
        );
        GO
        CREATE INDEX IX_{name}_G ON dbo.{name} (G);
        CREATE INDEX IX_{name}_H ON dbo.{name} (H1, H2);
        CREATE INDEX IX_{name}_F ON dbo.{name} (F);
        CREATE INDEX IX_{name}_N ON dbo.{name} (N);
        GO
        INSERT INTO dbo.{name} (Id, G, H1, H2, F, N, U, Pay)
        SELECT TOP (3000) ROW_NUMBER() OVER (ORDER BY (SELECT 1)),
            CONVERT(VARCHAR(20), ABS(CHECKSUM(NEWID())) % 100000), CONVERT(VARCHAR(20), ABS(CHECKSUM(NEWID())) % 1000),
            CONVERT(VARCHAR(20), ABS(CHECKSUM(NEWID())) % 1000), CONVERT(VARCHAR(10), ABS(CHECKSUM(NEWID())) % 100000),
            CONVERT(NVARCHAR(20), ABS(CHECKSUM(NEWID())) % 100000), CONVERT(VARCHAR(20), ABS(CHECKSUM(NEWID())) % 100000), 'payload'
        FROM sys.all_columns AS x CROSS JOIN sys.all_columns AS y;
        GO
        """;

    public static TheoryData<string> CaseNames() => [.. Cases.Select(c => c.Name)];

    [Theory]
    [MemberData(nameof(CaseNames))]
    public async Task ScannerFiresExactlyWhereTheTertiaryKeyCostsTheIndexOrder(string name)
    {
        var template = Cases.Single(c => c.Name == name).Template;
        var flaggedStatement = template.Replace("{T}", "TF", StringComparison.Ordinal);
        var controlStatement = template.Replace("{T}", "TC", StringComparison.Ordinal);

        var flaggedPlan = await PlanInSessionAsync(string.Empty, flaggedStatement);
        var controlPlan = await PlanInSessionAsync(string.Empty, controlStatement);
        var engineLosesIndexOrder = HasSort(flaggedPlan) && MentionsTertiaryWeights(flaggedPlan) && !HasSort(controlPlan);

        var catalog = await new LiveCatalogReader(Options.BuildConnectionString(DatabaseName)).ReadAsync();
        var flagged = ScanStatement(flaggedStatement, catalog);
        var control = ScanStatement(controlStatement, catalog);

        Assert.Equal(engineLosesIndexOrder, flagged.Count > 0);
        Assert.Empty(control);
    }

    private static List<OrderByCollationTertiaryKeyFinding> ScanStatement(string statement, SilentScan.Core.Catalog.DatabaseCatalog catalog)
    {
        var parseResult = SqlScriptParser.ParseText("test.sql", statement + ";");
        Assert.False(parseResult.HasErrors);
        return [.. OrderByCollationTertiaryKeyScanner.Scan(parseResult, catalog)];
    }

    private static bool HasSort(XDocument plan) =>
        plan.Descendants().Any(e => e.Name.LocalName == "RelOp" && (string?)e.Attribute("PhysicalOp") == "Sort");

    private static bool MentionsTertiaryWeights(XDocument plan) =>
        plan.Descendants().Any(e => e.Name.LocalName == "ScalarOperator"
            && ((string?)e.Attribute("ScalarString"))?.Contains("tertiary_weights", StringComparison.OrdinalIgnoreCase) == true);
}

public sealed class OrderByCollationTertiaryKeyOnDockerTests : OrderByCollationTertiaryKeyEngineAgreementTests
{
}

public sealed class OrderByCollationTertiaryKeyOnLatestTests : OrderByCollationTertiaryKeyEngineAgreementTests
{
    protected override SqlServerOptions Options => SqlServerOptions.LocalDockerLatest;
}
