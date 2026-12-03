using SilentScan.Core.Predicates;
using SilentScan.Core.Reporting.Sarif;

namespace SilentScan.Core.Reporting.RuleDocs.Tier1;

internal static class PartitionEliminationLost
{
    public static string RuleId => SarifRuleCatalog.Tier1RuleId(SargabilityFindingKind.PartitionEliminationLost);

    public static RuleDocContent Content { get; } = new(
        WhyItMatters: """
            A partitioned table is split into partitions by the value of one column, and the point
            of the split is that a query for a month, a customer range or a key can read only the
            partitions that hold those values. SQL Server decides which partitions to read from the
            comparison of the bare partitioning column with a value: equality, a range, BETWEEN or
            an IN list. When the column is wrapped in a function, arithmetic or a CAST or CONVERT,
            the engine no longer relates the comparison to the partition boundaries, and the
            executed plan reads every partition - as a scan over all of them, or as one seek in
            each partition. The plan shows all partitions accessed where the bare column would show
            one or two.

            The loss is silent: the query returns the same rows, an index on the column may even
            still be used, and the cost grows with the whole table instead of with the slice that
            was asked for. A conversion that the engine can seek through, such as CAST(column AS
            BIGINT), still reads every partition.
            """,
        HowToFixIt: """
            Compare the bare partitioning column with a value or a range. YEAR(OrderDate) = 2020
            becomes OrderDate >= '20200101' AND OrderDate < '20210101', and OrderDate + 0 = @d
            becomes OrderDate = @d. Where a conversion is needed, convert the value on the other
            side of the comparison to the column's type instead of converting the column.
            """,
        Examples:
        [
            new RuleDocExample(
                Title: "A date function on the partitioning column reads every partition",
                NoncompliantSql: """
                    CREATE PARTITION FUNCTION pf_order_year (DATETIME) AS RANGE RIGHT FOR VALUES ('20200101', '20210101', '20220101');
                    GO
                    CREATE PARTITION SCHEME ps_order_year AS PARTITION pf_order_year ALL TO ([PRIMARY]);
                    GO
                    CREATE TABLE dbo.Orders
                    (
                        OrderId   INT      NOT NULL,
                        OrderDate DATETIME NOT NULL
                    ) ON ps_order_year (OrderDate);
                    CREATE CLUSTERED INDEX CX_Orders ON dbo.Orders (OrderDate) ON ps_order_year (OrderDate);
                    GO
                    SELECT OrderId
                    FROM dbo.Orders
                    WHERE YEAR(OrderDate) = 2021;
                    """,
                NoncompliantExplanation: "YEAR(OrderDate) hides the partitioning column from the comparison, so all four partitions are read.",
                CompliantSql: """
                    SELECT OrderId
                    FROM dbo.Orders
                    WHERE OrderDate >= '20210101' AND OrderDate < '20220101';
                    """,
                CompliantExplanation: "The bare column is compared with a range, so only the partition that holds 2021 is read."),
            new RuleDocExample(
                Title: "Arithmetic on the partitioning column reads every partition",
                NoncompliantSql: """
                    CREATE PARTITION FUNCTION pf_tenant (INT) AS RANGE RIGHT FOR VALUES (1000, 2000, 3000);
                    GO
                    CREATE PARTITION SCHEME ps_tenant AS PARTITION pf_tenant ALL TO ([PRIMARY]);
                    GO
                    CREATE TABLE dbo.Events
                    (
                        TenantId INT NOT NULL,
                        Payload  INT NOT NULL
                    ) ON ps_tenant (TenantId);
                    CREATE CLUSTERED INDEX CX_Events ON dbo.Events (TenantId) ON ps_tenant (TenantId);
                    GO
                    SELECT Payload
                    FROM dbo.Events
                    WHERE TenantId + 0 = 1500;
                    """,
                NoncompliantExplanation: "TenantId + 0 is not the bare partitioning column, so all four partitions are read.",
                CompliantSql: """
                    SELECT Payload
                    FROM dbo.Events
                    WHERE TenantId = 1500;
                    """,
                CompliantExplanation: "The bare column is compared with the value, so only the partition that holds 1500 is read."),
            new RuleDocExample(
                Title: "A higher-precedence variable converts the partitioning column and reads every partition",
                NoncompliantSql: """
                    CREATE PARTITION FUNCTION pf_account (INT) AS RANGE RIGHT FOR VALUES (1000, 2000, 3000);
                    GO
                    CREATE PARTITION SCHEME ps_account AS PARTITION pf_account ALL TO ([PRIMARY]);
                    GO
                    CREATE TABLE dbo.Accounts
                    (
                        AccountId INT NOT NULL,
                        Balance   INT NOT NULL
                    ) ON ps_account (AccountId);
                    CREATE CLUSTERED INDEX CX_Accounts ON dbo.Accounts (AccountId) ON ps_account (AccountId);
                    GO
                    DECLARE @id BIGINT = 1500;
                    SELECT Balance
                    FROM dbo.Accounts
                    WHERE AccountId = @id;
                    """,
                NoncompliantExplanation: "BIGINT outranks INT, so the engine converts AccountId to BIGINT and no longer relates the comparison to the partition boundaries; all four partitions are read.",
                CompliantSql: """
                    DECLARE @id INT = 1500;
                    SELECT Balance
                    FROM dbo.Accounts
                    WHERE AccountId = @id;
                    """,
                CompliantExplanation: "The variable has the column's own type, so the column stays bare and only the partition that holds 1500 is read."),
        ]);
}
