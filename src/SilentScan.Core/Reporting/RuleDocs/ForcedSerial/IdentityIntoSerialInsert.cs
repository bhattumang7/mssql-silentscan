using SilentScan.Core.Reporting.Sarif;

namespace SilentScan.Core.Reporting.RuleDocs.ForcedSerial;

internal static class IdentityIntoSerialInsert
{
    public static string RuleId => SarifRuleCatalog.ForcedSerialIdentityIntoSerialInsertRuleId;

    public static RuleDocContent Content { get; } = new(
        WhyItMatters: """
            `SELECT IDENTITY(INT, 1, 1) AS Rid, ... INTO #t FROM ...` numbers the rows as it creates the
            table. In a real plan on SQL Server 2022 and 2025 the identity Compute Scalar and the Table
            Insert run in a serial zone above the Gather Streams, so a large load funnels every row through
            one thread. The same SELECT INTO without IDENTITY(), or numbering the rows with ROW_NUMBER(),
            inserts inside the parallel zone.
            """,
        HowToFixIt: """
            Create the target table first with an IDENTITY column and load it with INSERT ... SELECT, or
            number the rows with `ROW_NUMBER() OVER (ORDER BY ...)` in the SELECT INTO.
            """,
        Examples:
        [
            new RuleDocExample(
                Title: "SELECT INTO with IDENTITY()",
                NoncompliantSql: """
                    CREATE TABLE dbo.Lines (LineId INT NOT NULL, OrderId INT NOT NULL);
                    CREATE TABLE dbo.Orders (OrderId INT NOT NULL);
                    SELECT IDENTITY(INT, 1, 1) AS Rid, l.OrderId INTO #Numbered FROM dbo.Lines AS l JOIN dbo.Orders AS o ON o.OrderId = l.OrderId;
                    """,
                NoncompliantExplanation: "The identity compute and the insert into #Numbered run in a serial zone of the plan.",
                CompliantSql: """
                    CREATE TABLE dbo.Lines (LineId INT NOT NULL, OrderId INT NOT NULL);
                    CREATE TABLE dbo.Orders (OrderId INT NOT NULL);
                    SELECT ROW_NUMBER() OVER (ORDER BY l.LineId) AS Rid, l.OrderId INTO #Numbered FROM dbo.Lines AS l JOIN dbo.Orders AS o ON o.OrderId = l.OrderId;
                    """,
                CompliantExplanation: "ROW_NUMBER() numbers the rows without moving the insert out of the parallel zone."),
        ]);
}
