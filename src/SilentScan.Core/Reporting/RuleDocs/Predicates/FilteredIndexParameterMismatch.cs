using SilentScan.Core.Reporting.Sarif;

namespace SilentScan.Core.Reporting.RuleDocs.Predicates;

internal static class FilteredIndexParameterMismatch
{
    public static string RuleId => SarifRuleCatalog.FilteredIndexParameterMismatchRuleId;

    public static RuleDocContent Content { get; } = new(
        WhyItMatters: """
            A filtered index carries its own WHERE clause, evaluated once at index-build/maintenance
            time, that restricts which rows the index physically contains - CREATE INDEX
            IX_Orders_Open ON Orders(CustomerId) WHERE Status = 'Open' stores only the Open rows.
            For the optimizer to use that index for a query, it has to prove the query's own
            predicate can only ever need rows the filtered index actually contains - and it proves
            that with simple, syntactic matching against the index's filter expression, not general
            logical reasoning. That matching succeeds when the query restates the same condition
            using a LITERAL value: WHERE Status = 'Open' matches the index's filter directly, and
            the optimizer can use the index. It does not succeed when the query instead compares
            against a parameter or local variable: WHERE Status = @status is, from the optimizer's
            point of view, a predicate whose value isn't known until runtime, and it cannot prove -
            purely by matching expressions at compile time - that @status will always equal 'Open'
            for every future execution, even if in practice it always does.

            So a predicate on a column that carries a filtered index whose filter is a literal
            restatement of that exact comparison cannot use that index when written against a
            parameter or variable in a cached plan, no matter what value is actually passed at
            runtime - not because the value happens to be wrong on some call, but because the
            cached plan has to stay valid for every future value. The optimizer falls back to
            whatever other access path is available (a different, non-filtered index, or a scan)
            for every call.

            The same holds for every filter the optimizer can read as per-column ranges and not-null
            conditions, not only equality: a range (WHERE Score > 990), a list (WHERE Tag IN ('A', 'B'),
            stored as an OR of equalities), an exclusion (WHERE Status <> 0), IS NULL, or several of these
            joined by AND. The plan then shows the filtered index unused and an unmatched-indexes warning
            naming it. A filter that only requires the column to be not null (WHERE Opt IS NOT NULL) is
            different: any comparison of the column with a parameter already guarantees that, so the index
            is matched and the finding stays silent.

            This finding is also suppressed when another top-level condition of the same query block - its
            WHERE clause or a join condition - restricts that column to values inside the filter. The
            engine matches the filtered index by checking that the query's own conjuncts imply the filter,
            so Status = @status AND Status = 'Open' (or IN ('Open'), BETWEEN 'Open' AND 'Open', or
            Status >= 'Open' AND Status <= 'Open') uses the index, and so does Score > @min AND Score > 995
            for a filter of Score > 990, or Tag = @tag AND Tag IN ('A', 'B') for a list filter. A literal
            that is the same number, or the same text apart from trailing blanks and, under a
            case-insensitive collation, case, counts as the same value. It is silent as well when the filter
            constrains another column that the query leaves unconstrained, because a literal in place of the
            parameter would not match the index either; when the filter is not a conjunction of per-column
            conditions; when the index is disabled; and when the column is reached through a view or derived
            table, whose own conditions the scan does not read.

            This finding is suppressed when the statement carries OPTION (RECOMPILE): oracle-confirmed on SQL Server 2025, a
            statement that compiles against the real runtime value of the variable or parameter
            matches the filtered index and uses it, while the same statement without RECOMPILE
            scans the clustered index instead. A procedure created WITH
            RECOMPILE is still reported, because it compiles against the passed value without
            embedding it as a literal.
            """,
        HowToFixIt: """
            Add OPTION (RECOMPILE) to the statement, so the
            statement compiles against the real value and can match the filtered index, or write
            the filter literal into the query (dynamic SQL, or one statement per filter value).
            """,
        Examples:
        [
            new RuleDocExample(
                Title: "A filtered index that a parameterized predicate can never use",
                NoncompliantSql: """
                    CREATE TABLE dbo.Orders
                    (
                        OrderId    INT         NOT NULL PRIMARY KEY,
                        CustomerId INT         NOT NULL,
                        Status     VARCHAR(10) NOT NULL
                    );
                    CREATE INDEX IX_Orders_Open ON dbo.Orders(CustomerId) WHERE Status = 'Open';

                    GO
                    CREATE PROCEDURE dbo.FindOrdersByStatus (@status VARCHAR(10))
                    AS
                    SELECT OrderId
                    FROM dbo.Orders
                    WHERE CustomerId = 42 AND Status = @status;
                    """,
                NoncompliantExplanation: "IX_Orders_Open's own filter (Status = 'Open') can only be matched against a query that restates it with the literal 'Open' - comparing Status against @status can never satisfy that match at compile time, so this query can never use the index, even on a call where @status happens to be 'Open'.",
                CompliantSql: """
                    CREATE TABLE dbo.Orders
                    (
                        OrderId    INT         NOT NULL PRIMARY KEY,
                        CustomerId INT         NOT NULL,
                        Status     VARCHAR(10) NOT NULL
                    );
                    CREATE INDEX IX_Orders_Open ON dbo.Orders(CustomerId) WHERE Status = 'Open';

                    GO
                    CREATE PROCEDURE dbo.FindOpenOrders
                    AS
                    SELECT OrderId
                    FROM dbo.Orders
                    WHERE CustomerId = 42 AND Status = 'Open';
                    """,
                CompliantExplanation: "With the literal 'Open' written directly into the query, the predicate now matches the filtered index's own filter expression and the optimizer can use IX_Orders_Open - but only because this query is now hardcoded to that one status."),
            new RuleDocExample(
                Title: "A range filter that a parameterized bound can never satisfy",
                NoncompliantSql: """
                    CREATE TABLE dbo.Readings
                    (
                        ReadingId INT NOT NULL PRIMARY KEY,
                        SensorId  INT NOT NULL,
                        Value     INT NOT NULL
                    );
                    CREATE INDEX IX_Readings_High ON dbo.Readings(SensorId) INCLUDE (Value) WHERE Value > 990;

                    GO
                    CREATE PROCEDURE dbo.FindHighReadings (@minimum INT)
                    AS
                    SELECT ReadingId
                    FROM dbo.Readings
                    WHERE SensorId = 7 AND Value > @minimum;
                    """,
                NoncompliantExplanation: "IX_Readings_High holds only the rows with Value > 990. Comparing Value with @minimum tells the optimizer only that Value is not null, never which values qualify, so it cannot prove the query stays inside the index and leaves the index unused, with an unmatched-indexes warning in the plan, even when @minimum is 995.",
                CompliantSql: """
                    CREATE TABLE dbo.Readings
                    (
                        ReadingId INT NOT NULL PRIMARY KEY,
                        SensorId  INT NOT NULL,
                        Value     INT NOT NULL
                    );
                    CREATE INDEX IX_Readings_High ON dbo.Readings(SensorId) INCLUDE (Value) WHERE Value > 990;

                    GO
                    CREATE PROCEDURE dbo.FindHighReadings (@minimum INT)
                    AS
                    SELECT ReadingId
                    FROM dbo.Readings
                    WHERE SensorId = 7 AND Value > @minimum AND Value > 990;
                    """,
                CompliantExplanation: "Restating the filter bound as a literal in the same WHERE clause lets the optimizer prove the query's own conditions imply the index filter, so IX_Readings_High is matched."),
        ]);
}
