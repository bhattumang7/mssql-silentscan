using SilentScan.Core.Predicates;
using SilentScan.Tests.Support;

namespace SilentScan.Tests.Predicates;

[Trait("Category", "Oracle")]
[Trait("Rule", FindingRuleIds.OrAcrossColumnsWithOuterReferenceRuleId)]
public sealed class OrAcrossColumnsPairedOracleTests : RuleOracle
{
    private const string InJoin = "or-across-columns-in-join-on";

    private const string InApply = "or-across-columns-in-cross-apply";

    private const string InExists = "or-across-columns-in-correlated-exists";

    private static readonly string JoinSetup = SetupFor("dbo", string.Empty);

    private static readonly string SubquerySetup = SetupFor("sales", "CREATE SCHEMA sales;\nGO\n");

    protected override IReadOnlyList<string> ScannerOnlyForms => [StatementForms.Procedure, StatementForms.View, StatementForms.DynamicSql];

    protected override IReadOnlyList<Func<IFinding, IFinding>> ClaimMutations { get; } =
    [
        finding => ((OrAcrossColumnsFinding)finding) with { TableQualifiedName = "dbo.Other" },
        finding => ((OrAcrossColumnsFinding)finding) with { ArmColumns = ["Missing", "AlsoMissing"] },
        finding => ((OrAcrossColumnsFinding)finding) with { TableReferenceText = "dbo.Orders AS unknown" },
    ];

    protected override IReadOnlyList<OracleCase> FiringCases { get; } =
    [
        new(InJoin, JoinSetup, "SELECT AccountId, OrderId FROM dbo.Accounts JOIN dbo.Orders AS o ON o.BuyerId = AccountId OR o.SellerId = AltId;"),
        new(InApply, SubquerySetup, "SELECT AccountId, x.OrderId FROM sales.Accounts CROSS APPLY (SELECT o.OrderId FROM sales.Orders AS o WHERE o.BuyerId = AccountId OR o.SellerId = AltId) AS x;"),
        new(InExists, SubquerySetup, "SELECT AccountId FROM sales.Accounts WHERE EXISTS (SELECT 1 FROM sales.Orders AS o WHERE o.BuyerId = AccountId OR o.SellerId = AltId);"),
    ];

    protected override IReadOnlyList<SilentCase> SilentCases { get; } =
    [
        Silent(InJoin, "same-column-arms", JoinSetup, "SELECT AccountId, OrderId FROM dbo.Accounts JOIN dbo.Orders AS o ON o.BuyerId = AccountId OR o.BuyerId = AltId;"),
        Silent(InJoin, "same-column-arms", JoinSetup, "SELECT AccountId, OrderId FROM dbo.Accounts JOIN dbo.Orders AS o ON o.BuyerId IN (AccountId, AltId);", "in-list-on-one-column"),
        Silent(InJoin, "uncorrelated-arms", JoinSetup, "SELECT AccountId, OrderId FROM dbo.Accounts JOIN dbo.Orders AS o ON o.BuyerId = 5 OR o.SellerId = 7;"),
        Silent(InJoin, "arm-column-without-index-lead", JoinSetup, "SELECT AccountId, OrderId FROM dbo.Accounts JOIN dbo.Orders AS o ON o.BuyerId = AccountId OR o.Memo = AccountId;"),
        Silent(InJoin, "arm-compared-with-conversion", JoinSetup, "SELECT AccountId, OrderId FROM dbo.Accounts JOIN dbo.Orders AS o ON o.BuyerCode = CodeN OR o.SellerId = AltId;"),
        Silent(InJoin, "preserved-side-of-outer-join", JoinSetup, "SELECT AccountId, OrderId FROM dbo.Accounts RIGHT JOIN dbo.Orders AS o ON o.BuyerId = AccountId OR o.SellerId = AltId;"),
        Silent(InJoin, "seekable-conjunct-on-index-lead", JoinSetup, "SELECT AccountId, OrderId FROM dbo.Accounts JOIN dbo.Orders AS o ON o.OrderId = AccountId AND (o.BuyerId = AccountId OR o.SellerId = AltId);"),
        Silent(InJoin, "seek-hint-on-table", JoinSetup, "SELECT AccountId, OrderId FROM dbo.Accounts JOIN dbo.Orders AS o WITH (FORCESEEK) ON o.BuyerId = AccountId OR o.SellerId = AltId;"),
        Silent(InJoin, "arms-split-into-union", JoinSetup, "SELECT AccountId, OrderId FROM dbo.Accounts JOIN dbo.Orders AS o ON o.BuyerId = AccountId UNION SELECT AccountId, OrderId FROM dbo.Accounts JOIN dbo.Orders AS p ON p.SellerId = AltId;"),
        Silent(InApply, "outer-apply", SubquerySetup, "SELECT AccountId, x.OrderId FROM sales.Accounts OUTER APPLY (SELECT o.OrderId FROM sales.Orders AS o WHERE o.BuyerId = AccountId OR o.SellerId = AltId) AS x;"),
        Silent(InApply, "apply-subquery-with-row-shaping", SubquerySetup, "SELECT AccountId, x.OrderId FROM sales.Accounts CROSS APPLY (SELECT TOP (1) o.OrderId FROM sales.Orders AS o WHERE o.BuyerId = AccountId OR o.SellerId = AltId ORDER BY o.OrderId) AS x;"),
        Silent(InExists, "negated-exists", SubquerySetup, "SELECT AccountId FROM sales.Accounts WHERE NOT EXISTS (SELECT 1 FROM sales.Orders AS o WHERE o.BuyerId = AccountId OR o.SellerId = AltId);"),
        Silent(InExists, "exists-under-or", SubquerySetup, "SELECT AccountId FROM sales.Accounts WHERE EXISTS (SELECT 1 FROM sales.Orders AS o WHERE o.BuyerId = AccountId) OR EXISTS (SELECT 1 FROM sales.Orders AS p WHERE p.SellerId = AltId);"),
        Silent(InExists, "exists-under-or", SubquerySetup, "SELECT AccountId FROM sales.Accounts WHERE Tier = 2 OR EXISTS (SELECT 1 FROM sales.Orders AS o WHERE o.BuyerId = AccountId OR o.SellerId = AltId);", "exists-beside-another-disjunct"),
    ];

    private static SilentCase Silent(string partner, string entry, string setup, string statement, string? name = null) =>
        new(new(name ?? entry, setup, statement, entry), partner);

    private static string SetupFor(string schema, string prefix) =>
        prefix
        + $$"""
        CREATE TABLE {{schema}}.Accounts (AccountId INT NOT NULL PRIMARY KEY, AltId INT NOT NULL, Tier INT NOT NULL, CodeN NVARCHAR(20) NOT NULL);
        CREATE TABLE {{schema}}.Orders (OrderId INT NOT NULL PRIMARY KEY, BuyerId INT NOT NULL, SellerId INT NOT NULL, Memo INT NOT NULL, BuyerCode VARCHAR(20) NOT NULL, Pad CHAR(100) NOT NULL DEFAULT 'x');
        CREATE INDEX IX_Orders_Buyer ON {{schema}}.Orders (BuyerId);
        CREATE INDEX IX_Orders_Seller ON {{schema}}.Orders (SellerId);
        CREATE INDEX IX_Orders_Code ON {{schema}}.Orders (BuyerCode);
        GO
        INSERT INTO {{schema}}.Accounts (AccountId, AltId, Tier, CodeN)
        SELECT TOP (100) ROW_NUMBER() OVER (ORDER BY (SELECT NULL)), ROW_NUMBER() OVER (ORDER BY (SELECT NULL)) + 1, ROW_NUMBER() OVER (ORDER BY (SELECT NULL)) % 3,
            CAST(ROW_NUMBER() OVER (ORDER BY (SELECT NULL)) AS NVARCHAR(20))
        FROM sys.all_objects a CROSS JOIN sys.all_objects b;
        INSERT INTO {{schema}}.Orders (OrderId, BuyerId, SellerId, Memo, BuyerCode)
        SELECT TOP (20000) ROW_NUMBER() OVER (ORDER BY (SELECT NULL)), ROW_NUMBER() OVER (ORDER BY (SELECT NULL)),
            20001 - ROW_NUMBER() OVER (ORDER BY (SELECT NULL)), ROW_NUMBER() OVER (ORDER BY (SELECT NULL)),
            CAST(ROW_NUMBER() OVER (ORDER BY (SELECT NULL)) AS VARCHAR(20))
        FROM sys.all_objects a CROSS JOIN sys.all_objects b;
        GO
        """;
}
