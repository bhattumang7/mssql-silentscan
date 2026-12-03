using SilentScan.Core.Reporting.Sarif;

namespace SilentScan.Core.Reporting.RuleDocs.Predicates;

internal static class WindowPartitionVariableBelowCompat160
{
    public static string RuleId => SarifRuleCatalog.WindowPartitionVariableBelowCompat160RuleId;

    public static RuleDocContent Content { get; } = new(
        WhyItMatters: """
            A common way to pick one row per group is a derived table or CTE that numbers the rows with
            `ROW_NUMBER() OVER (PARTITION BY AccountId ORDER BY ...)`, with an outer query that filters
            on `AccountId`. A filter on a partition column can be applied before the numbering, because
            it only removes whole groups, so a well-behaved optimizer seeks the index on `AccountId` and
            numbers only the rows it finds.

            Below database compatibility level 160 that only happens for a literal. When the filter
            compares the column with a variable or a procedure parameter, real plans on SQL Server 2022
            and 2025 keep the filter above the window function: the table is read without a seek on the
            column and every row is numbered before the filter throws most of them away. At level 160 or
            higher, with the optimizer hotfixes enabled, or with OPTION (RECOMPILE), the same filter
            reaches the index.

            The finding is silent when the filter uses a literal, when the compatibility level (or a
            QUERY_OPTIMIZER_COMPATIBILITY_LEVEL hint) is 160 or higher, when the QUERY_OPTIMIZER_HOTFIXES
            database scoped configuration is ON or the statement enables the hotfixes with
            USE HINT('ENABLE_QUERY_OPTIMIZER_HOTFIXES') or QUERYTRACEON 4199, when the filtered column is
            not a PARTITION BY column of every window function, when the statement has
            OPTION (RECOMPILE), and when the column does not lead an index.
            """,
        HowToFixIt: """
            Raise the database compatibility level to 160 or higher, turn on the QUERY_OPTIMIZER_HOTFIXES
            database scoped configuration or add `OPTION (USE HINT('ENABLE_QUERY_OPTIMIZER_HOTFIXES'))`, add `OPTION (RECOMPILE)` or
            `OPTION (USE HINT('QUERY_OPTIMIZER_COMPATIBILITY_LEVEL_160'))` to the statement, or repeat
            the filter on the partition column inside the derived table or CTE so the rows are removed
            before they are numbered.
            """,
        Examples:
        [
            new RuleDocExample(
                Title: "A parameter filter on the PARTITION BY column of a numbered derived table",
                NoncompliantSql: """
                    ALTER DATABASE CURRENT SET COMPATIBILITY_LEVEL = 140;

                    CREATE TABLE dbo.Events (EventId INT NOT NULL PRIMARY KEY, AccountId INT NOT NULL, HappenedAt DATETIME2 NOT NULL);
                    CREATE INDEX IX_Events_Account ON dbo.Events (AccountId);
                    GO
                    CREATE PROCEDURE dbo.LatestEvent @AccountId INT
                    AS
                    SELECT numbered.EventId
                    FROM (SELECT EventId, AccountId, ROW_NUMBER() OVER (PARTITION BY AccountId ORDER BY HappenedAt DESC) AS Position FROM dbo.Events) AS numbered
                    WHERE numbered.AccountId = @AccountId AND numbered.Position = 1;
                    """,
                NoncompliantExplanation: "At a compatibility level below 160 the filter on @AccountId is applied after the window function, so dbo.Events is read without a seek on IX_Events_Account.",
                CompliantSql: """
                    ALTER DATABASE CURRENT SET COMPATIBILITY_LEVEL = 140;

                    CREATE TABLE dbo.Events (EventId INT NOT NULL PRIMARY KEY, AccountId INT NOT NULL, HappenedAt DATETIME2 NOT NULL);
                    CREATE INDEX IX_Events_Account ON dbo.Events (AccountId);
                    GO
                    CREATE PROCEDURE dbo.LatestEvent @AccountId INT
                    AS
                    SELECT numbered.EventId
                    FROM (SELECT EventId, AccountId, ROW_NUMBER() OVER (PARTITION BY AccountId ORDER BY HappenedAt DESC) AS Position FROM dbo.Events WHERE AccountId = @AccountId) AS numbered
                    WHERE numbered.Position = 1;
                    """,
                CompliantExplanation: "The filter sits inside the derived table, so only the rows of one account are read and numbered."),
        ]);
}
