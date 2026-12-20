using SilentScan.Core.Predicates;
using SilentScan.Tests.Support;

namespace SilentScan.Tests.Predicates;

[Trait("Category", "Oracle")]
[Trait("Rule", FindingRuleIds.SetOptionNumericRoundabortOnBlocksIndexedFeatureRuleId)]
public sealed class SetOptionNumericRoundabortOnPairedOracleTests : RuleOracle
{
    private const string Tables = """
        CREATE TABLE dbo.Orders (OrderId INT NOT NULL, CustomerId INT NOT NULL, IsActive BIT NOT NULL);
        GO
        CREATE INDEX IX_Orders_ActiveCustomer ON dbo.Orders(CustomerId) WHERE IsActive = 1;
        GO
        INSERT INTO dbo.Orders (OrderId, CustomerId, IsActive)
        SELECT TOP (20000) ROW_NUMBER() OVER (ORDER BY (SELECT NULL)), ROW_NUMBER() OVER (ORDER BY (SELECT NULL)), 1
        FROM sys.all_objects a CROSS JOIN sys.all_objects b;
        GO
        """;

    private const string Query = "SELECT CustomerId FROM dbo.Orders WHERE IsActive = 1 AND CustomerId = 5;";

    private const string Compiled = "module-sets-the-blocking-option";

    private const string Statement = "EXEC dbo.P;";

    protected override IReadOnlyList<Func<IFinding, IFinding>> ClaimMutations { get; } =
    [
        finding => ((SetOptionFinding)finding) with { ModuleQualifiedName = "dbo.Other" },
    ];

    protected override IReadOnlyList<OracleCase> FiringCases { get; } =
    [
        new(Compiled, Tables + "\nCREATE PROCEDURE dbo.P AS \nSET NUMERIC_ROUNDABORT ON; \n" + Query + "\nGO\n", Statement),
        new("index-that-only-includes-a-computed-column",
            "CREATE TABLE dbo.C (A INT NOT NULL, B INT NOT NULL, C2 AS (B * 2), P CHAR(200) NOT NULL DEFAULT 'x');\nGO\nCREATE INDEX IX_C_A ON dbo.C (A) INCLUDE (C2);\nGO\n"
            + "INSERT INTO dbo.C (A, B) SELECT TOP (20000) ROW_NUMBER() OVER (ORDER BY (SELECT NULL)), 1 FROM sys.all_objects x CROSS JOIN sys.all_objects y;\nGO\n"
            + "CREATE PROCEDURE dbo.P AS \nSET NUMERIC_ROUNDABORT ON; \nSELECT A FROM dbo.C WHERE A = 5;\nGO\n",
            Statement, Compiled),
        new("computed-index-used-for-ordering", Computed("SELECT TOP (5) A FROM dbo.C ORDER BY C2;"), Statement, Compiled),
        new("computed-index-used-for-grouping", Computed("SELECT C2, COUNT(*) AS N FROM dbo.C GROUP BY C2;"), Statement, Compiled),
        new("computed-index-used-for-a-join", Computed("SELECT C.C2 FROM (VALUES (6)) AS V(Id) JOIN dbo.C AS C ON C.C2 = V.Id;"), Statement, Compiled),
        new("filtered-index-implied-by-a-narrower-range",
            "CREATE TABLE dbo.F (A INT NOT NULL, B INT NOT NULL, P CHAR(200) NOT NULL DEFAULT 'x');\nGO\n"
            + "INSERT INTO dbo.F (A, B) SELECT r, r FROM (SELECT TOP (20000) ROW_NUMBER() OVER (ORDER BY (SELECT NULL)) AS r FROM sys.all_objects x CROSS JOIN sys.all_objects y) AS n;\nGO\n"
            + "CREATE INDEX IX_F_A ON dbo.F (A) INCLUDE (B) WHERE A > 19000;\nGO\n"
            + "CREATE PROCEDURE dbo.P AS \nSET NUMERIC_ROUNDABORT ON; \nSELECT B FROM dbo.F WHERE A > 19990;\nGO\n",
            Statement, Compiled),
    ];

    private static string Computed(string query) =>
        "CREATE TABLE dbo.C (A INT NOT NULL, B INT NOT NULL, C2 AS (B * 2), P CHAR(200) NOT NULL DEFAULT 'x');\nGO\nCREATE INDEX IX_C_C2 ON dbo.C (C2) INCLUDE (A);\nGO\n"
        + "INSERT INTO dbo.C (A, B) SELECT r, r FROM (SELECT TOP (20000) ROW_NUMBER() OVER (ORDER BY (SELECT NULL)) AS r FROM sys.all_objects x CROSS JOIN sys.all_objects y) AS n;\nGO\n"
        + "CREATE PROCEDURE dbo.P AS \nSET NUMERIC_ROUNDABORT ON; \n" + query + "\nGO\n";

    protected override IReadOnlyList<SilentCase> SilentCases { get; } =
    [
        new(new("module-sets-the-safe-value", Tables + "\nCREATE PROCEDURE dbo.P AS \nSET NUMERIC_ROUNDABORT OFF; \n" + Query + "\nGO\n", Statement), Compiled, OwnSetup: true),
    ];
}
