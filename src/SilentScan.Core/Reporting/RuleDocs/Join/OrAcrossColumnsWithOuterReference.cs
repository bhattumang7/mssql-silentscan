using SilentScan.Core.Reporting.Sarif;

namespace SilentScan.Core.Reporting.RuleDocs.Join;

internal static class OrAcrossColumnsWithOuterReference
{
    public static string RuleId => SarifRuleCatalog.OrAcrossColumnsWithOuterReferenceRuleId;

    public static RuleDocContent Content { get; } = new(
        WhyItMatters: """
            A condition such as `i.BillingAccountId = o.BillingAccountId OR i.ShippingAccountId = o.ShippingAccountId`
            asks for the rows of one table that match on either of two columns, and each of those columns
            can lead its own index. When the OR is uncorrelated, or when every arm tests the same column,
            SQL Server turns it into one index seek per arm. When at least one arm reads a column of
            another table, a real plan on SQL Server 2022 and 2025, at every compatibility level from 130
            up, does not: it reads the whole table with a scan under a Table Spool and re-tests the OR for
            every row of the other input, even though both columns have an index.

            The shape is a top-level OR in a JOIN ... ON, in the WHERE of a plain CROSS APPLY subquery,
            or in the WHERE of a plain correlated EXISTS subquery. The same condition inside NOT EXISTS or
            OUTER APPLY, with `EXISTS (...) OR EXISTS (...)`, or with a FORCESEEK hint on the table, seeks
            each index. The finding is silent when an arm column has no index of its own to lead, when an
            arm needs a conversion of its column, when no arm reads another table, when another condition
            on the table already narrows it by a leading index key, or when every arm compares with the
            same indexed column of the other table, because the engine can then read the first table once
            and seek the other one instead.

            A small table can be cheaper to scan than to seek twice, so the finding states what the plan
            does, not that the query is slow.
            """,
        HowToFixIt: """
            Write one join, or one EXISTS, for each column and combine the results with UNION (rows that
            match on both columns are returned once), or OR the EXISTS predicates together. When the query
            has to keep its shape, a `WITH (FORCESEEK)` hint on the inner table makes the engine seek each
            index.
            """,
        Examples:
        [
            new RuleDocExample(
                Title: "A join that matches on either of two column pairs",
                NoncompliantSql: """
                    CREATE TABLE dbo.Orders (OrderId INT NOT NULL PRIMARY KEY, BillingAccountId INT NOT NULL, ShippingAccountId INT NOT NULL);
                    CREATE TABLE dbo.Invoices (InvoiceId INT NOT NULL PRIMARY KEY, BillingAccountId INT NOT NULL, ShippingAccountId INT NOT NULL);
                    CREATE INDEX IX_Invoices_Billing ON dbo.Invoices (BillingAccountId);
                    CREATE INDEX IX_Invoices_Shipping ON dbo.Invoices (ShippingAccountId);

                    SELECT o.OrderId, i.InvoiceId
                    FROM dbo.Orders AS o
                    JOIN dbo.Invoices AS i ON i.BillingAccountId = o.BillingAccountId OR i.ShippingAccountId = o.ShippingAccountId;
                    """,
                NoncompliantExplanation: "BillingAccountId and ShippingAccountId each lead an index on dbo.Invoices, but the OR reads dbo.Orders, so the plan scans dbo.Invoices under a Table Spool for every order instead of seeking IX_Invoices_Billing and IX_Invoices_Shipping.",
                CompliantSql: """
                    CREATE TABLE dbo.Orders (OrderId INT NOT NULL PRIMARY KEY, BillingAccountId INT NOT NULL, ShippingAccountId INT NOT NULL);
                    CREATE TABLE dbo.Invoices (InvoiceId INT NOT NULL PRIMARY KEY, BillingAccountId INT NOT NULL, ShippingAccountId INT NOT NULL);
                    CREATE INDEX IX_Invoices_Billing ON dbo.Invoices (BillingAccountId);
                    CREATE INDEX IX_Invoices_Shipping ON dbo.Invoices (ShippingAccountId);

                    SELECT o.OrderId, i.InvoiceId
                    FROM dbo.Orders AS o
                    JOIN dbo.Invoices AS i ON i.BillingAccountId = o.BillingAccountId
                    UNION
                    SELECT o.OrderId, i.InvoiceId
                    FROM dbo.Orders AS o
                    JOIN dbo.Invoices AS i ON i.ShippingAccountId = o.ShippingAccountId;
                    """,
                CompliantExplanation: "Each branch compares one column, so each branch seeks its own index; UNION returns a pair that matches on both columns once."),
        ]);
}
