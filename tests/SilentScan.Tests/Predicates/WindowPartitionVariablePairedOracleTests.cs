using SilentScan.Core.Predicates;
using SilentScan.Tests.Support;

namespace SilentScan.Tests.Predicates;

[Trait("Category", "Oracle")]
[Trait("Rule", FindingRuleIds.WindowPartitionVariableBelowCompat160RuleId)]
public sealed class WindowPartitionVariablePairedOracleTests : RuleOracle
{
    private const string Setup = """
        CREATE TABLE dbo.Events (EventId INT NOT NULL PRIMARY KEY, AccountId INT NOT NULL, Other INT NOT NULL, HappenedAt DATETIME NOT NULL, Pad CHAR(100) NOT NULL DEFAULT 'x');
        GO
        CREATE INDEX IX_Events_Account ON dbo.Events (AccountId);
        GO
        INSERT INTO dbo.Events (EventId, AccountId, Other, HappenedAt)
        SELECT n, n % 2000 + 1, n % 50, DATEADD(MINUTE, n, '2020-01-01')
        FROM (SELECT TOP (60000) CAST(ROW_NUMBER() OVER (ORDER BY (SELECT NULL)) AS INT) AS n FROM sys.all_objects a CROSS JOIN sys.all_objects b) AS numbers;
        GO
        CREATE TABLE dbo.Plain (EventId INT NOT NULL PRIMARY KEY, AccountId INT NOT NULL, HappenedAt DATETIME NOT NULL, Pad CHAR(100) NOT NULL DEFAULT 'x');
        GO
        INSERT INTO dbo.Plain (EventId, AccountId, HappenedAt)
        SELECT EventId, AccountId, HappenedAt FROM dbo.Events;
        GO
        """;

    private const string Fires = "variable-on-window-partition-column-below-compat-160";

    private const string Statement = "EXEC dbo.P 7;";

    private const string Inner = "SELECT EventId, AccountId, Other, ROW_NUMBER() OVER (PARTITION BY AccountId ORDER BY HappenedAt) AS Position FROM dbo.Events";

    protected override int? MaximumCompatibilityLevel => 159;

    protected override IReadOnlyList<Func<IFinding, IFinding>> ClaimMutations { get; } =
    [
        finding => ((WindowPartitionVariableFinding)finding) with { TableQualifiedName = "dbo.Other" },
        finding => ((WindowPartitionVariableFinding)finding) with { PartitionColumn = "Missing" },
    ];

    protected override IReadOnlyList<OracleCase> FiringCases { get; } =
    [
        new(Fires, Procedure($"SELECT n.EventId FROM ({Inner}) AS n WHERE n.AccountId = @a AND n.Position = 1;"), Statement),
        new("variable-on-window-partition-column-in-cte", Procedure($"WITH n AS ({Inner}) SELECT n.EventId FROM n WHERE n.AccountId = @a AND n.Position = 1;"), Statement, Fires),
        new("variable-on-window-partition-column-over-a-nolock-table", Procedure($"SELECT n.EventId FROM ({Inner.Replace("dbo.Events", "dbo.Events WITH (NOLOCK)", StringComparison.Ordinal)}) AS n WHERE n.AccountId = @a AND n.Position = 1;"), Statement, Fires),
        new("variable-on-window-partition-column-beside-a-constant-row-join", Procedure($"SELECT n.EventId FROM ({Inner} CROSS JOIN (SELECT 1 AS J) AS m) AS n CROSS JOIN (SELECT 1 AS K) AS o WHERE n.AccountId = @a AND n.Position = 1;"), Statement, Fires),
    ];

    protected override IReadOnlyList<SilentCase> SilentCases { get; } =
    [
        Silent("literal-instead-of-variable", $"SELECT n.EventId FROM ({Inner}) AS n WHERE n.AccountId = 7 AND n.Position = 1;"),
        Silent("compat-160-or-higher", $"SELECT n.EventId FROM ({Inner}) AS n WHERE n.AccountId = @a AND n.Position = 1 OPTION (USE HINT('QUERY_OPTIMIZER_COMPATIBILITY_LEVEL_160'));"),
        Silent("table-hint-chooses-the-access-path", $"SELECT n.EventId FROM ({Inner.Replace("dbo.Events", "dbo.Events WITH (FORCESCAN)", StringComparison.Ordinal)}) AS n WHERE n.AccountId = @a AND n.Position = 1;"),
        Silent("filter-column-not-partitioned", $"SELECT n.EventId FROM ({Inner}) AS n WHERE n.Other = @a AND n.Position = 1;"),
        Silent("statement-with-option-recompile", $"SELECT n.EventId FROM ({Inner}) AS n WHERE n.AccountId = @a AND n.Position = 1 OPTION (RECOMPILE);"),
        Silent("query-optimizer-hotfixes-enabled", $"SELECT n.EventId FROM ({Inner}) AS n WHERE n.AccountId = @a AND n.Position = 1 OPTION (USE HINT('ENABLE_QUERY_OPTIMIZER_HOTFIXES'));"),
        Silent("partition-column-without-index-lead", "SELECT n.EventId FROM (SELECT EventId, AccountId, ROW_NUMBER() OVER (PARTITION BY AccountId ORDER BY HappenedAt) AS Position FROM dbo.Plain) AS n WHERE n.AccountId = @a AND n.Position = 1;"),
    ];

    private static string Procedure(string body) => Setup + $"\nCREATE PROCEDURE dbo.P @a INT AS BEGIN {body} END\nGO\n";

    private static SilentCase Silent(string entry, string body) => new(new(entry, Procedure(body), Statement, entry), Fires, OwnSetup: true);
}
