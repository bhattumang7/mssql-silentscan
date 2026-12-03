using SilentScan.Core.Reporting.Sarif;

namespace SilentScan.Core.Reporting.RuleDocs.IndexShape;

internal static class LaterKeyPredicatesResidual
{
    public static string RuleId => SarifRuleCatalog.LaterKeyPredicatesResidualRuleId;

    public static RuleDocContent Content { get; } = new(
        WhyItMatters: """
            A seek on a composite index walks the key columns in order and stops at the first column
            that cannot extend it. The predicates on the key columns after that point are not used to
            narrow the seek: they appear as residual predicates in the plan and are checked against
            every row the seek reads. Two shapes end the seek early. A key column stored in the
            opposite sort direction after a column matched with a list of several values (IN, or OR
            of equalities) ends it, and any equality or list predicate on a key column after a range
            column ends it. The statement still returns the right rows, but it reads every row in the
            range the seek covers instead of only the rows that satisfy the later predicates. This
            only fires when the index holds every column the statement reads and no other index on
            the table seeks as many of the key columns; lists that multiply to more than 64
            combinations end the seek whatever the key order, so they are not reported.
            """,
        HowToFixIt: """
            Create the index with every key column in one sort direction, or put the equality and
            list columns before the range column in the key order, so the seek reaches the later
            predicates.
            """,
        Examples:
        [
            new RuleDocExample(
                Title: "A descending key column after a list of values",
                NoncompliantSql: """
                    CREATE TABLE dbo.Orders (OrderId INT NOT NULL PRIMARY KEY, CustomerId INT NOT NULL, OrderDate DATE NOT NULL);
                    CREATE INDEX IX_Orders_Customer_Date ON dbo.Orders (CustomerId ASC, OrderDate DESC);

                    SELECT OrderId
                    FROM dbo.Orders
                    WHERE CustomerId IN (10, 20) AND OrderDate >= '2024-01-01';
                    """,
                NoncompliantExplanation: "CustomerId is matched with two values and OrderDate is stored in the opposite direction, so the seek stops after CustomerId and the predicate on OrderDate becomes a residual predicate checked against every row of both customers.",
                CompliantSql: """
                    CREATE INDEX IX_Orders_Customer_Date_Ascending ON dbo.Orders (CustomerId, OrderDate);

                    SELECT OrderId
                    FROM dbo.Orders
                    WHERE CustomerId IN (10, 20) AND OrderDate >= '2024-01-01';
                    """,
                CompliantExplanation: "With both key columns ascending, the seek reaches OrderDate under each customer."),
            new RuleDocExample(
                Title: "An equality on a key column after a range column",
                NoncompliantSql: """
                    CREATE TABLE dbo.Events (EventId INT NOT NULL PRIMARY KEY, EventTime DATETIME2(3) NOT NULL, Kind INT NOT NULL);
                    CREATE INDEX IX_Events_Time_Kind ON dbo.Events (EventTime, Kind);

                    SELECT EventId
                    FROM dbo.Events
                    WHERE EventTime >= '2024-01-01' AND Kind = 3;
                    """,
                NoncompliantExplanation: "The range on EventTime ends the seek, so the equality on Kind is a residual predicate checked against every event since the start date.",
                CompliantSql: """
                    CREATE INDEX IX_Events_Kind_Time ON dbo.Events (Kind, EventTime);

                    SELECT EventId
                    FROM dbo.Events
                    WHERE EventTime >= '2024-01-01' AND Kind = 3;
                    """,
                CompliantExplanation: "With the equality column first, the seek narrows to Kind = 3 and then to the start date."),
        ]);
}
