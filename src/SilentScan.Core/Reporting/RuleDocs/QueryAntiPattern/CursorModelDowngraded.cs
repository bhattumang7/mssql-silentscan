using SilentScan.Core.Predicates;
using SilentScan.Core.Reporting.Sarif;

namespace SilentScan.Core.Reporting.RuleDocs.QueryAntiPattern;

internal static class CursorModelDowngraded
{
    public static string RuleId => SarifRuleCatalog.QueryAntiPatternRuleId(QueryAntiPatternFindingKind.CursorModelDowngraded);

    public static RuleDocContent Content { get; } = new(
        WhyItMatters: """
            A cursor declared KEYSET or DYNAMIC promises that the rows it returns follow changes
            other sessions make while it is open. For some queries the engine cannot keep that
            promise, and it quietly creates a STATIC cursor instead: a read-only snapshot taken at
            OPEN. No error and no warning is raised; sp_describe_cursor is the only place the real
            type shows.

            Checked on SQL Server 2022 and 2025: DISTINCT, GROUP BY, HAVING, an aggregate or window
            function in the select list, and UNION, UNION ALL, EXCEPT or INTERSECT turn a KEYSET or
            DYNAMIC cursor into a STATIC one, and a KEYSET cursor over a heap with no unique index
            does the same. A KEYSET cursor over a table with a primary key or a unique index keeps
            its type, and so does a cursor whose aggregate sits in a scalar subquery. A DYNAMIC cursor
            over one table whose ORDER BY no index supports becomes KEYSET: rows added after OPEN do
            not appear.

            Code that relies on seeing later changes, or on updating through the cursor, then works
            on stale data without any sign of it.
            """,
        HowToFixIt: """
            Declare the cursor STATIC (or INSENSITIVE) when a snapshot is what is wanted, so the
            behaviour is explicit. When the live type is needed, remove the construct that forces
            the snapshot, or give the table a unique index.
            """,
        Examples:
        [
            new RuleDocExample(
                Title: "A KEYSET cursor over DISTINCT",
                NoncompliantSql: """
                    CREATE TABLE dbo.Orders (OrderId INT NOT NULL PRIMARY KEY, CustomerId INT NOT NULL);

                    DECLARE customers CURSOR LOCAL KEYSET FOR
                        SELECT DISTINCT CustomerId FROM dbo.Orders;
                    """,
                NoncompliantExplanation: "DISTINCT makes the engine create a STATIC read-only cursor instead of the KEYSET one that was declared.",
                CompliantSql: """
                    DECLARE customers CURSOR LOCAL STATIC FOR
                        SELECT DISTINCT CustomerId FROM dbo.Orders;
                    """,
                CompliantExplanation: "Declaring STATIC states the snapshot behaviour the cursor actually has."),
        ]);
}
