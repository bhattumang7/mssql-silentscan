using SilentScan.Core.Reporting.Sarif;

namespace SilentScan.Core.Reporting.RuleDocs.ForcedSerial;

internal static class DynamicCursor
{
    public static string RuleId => SarifRuleCatalog.ForcedSerialDynamicCursorRuleId;

    public static RuleDocContent Content { get; } = new(
        WhyItMatters: """
            A DYNAMIC cursor reads its rows as they are fetched, and the plan of its defining SELECT cannot run in
            parallel. Over a large table the query pays for that on every OPEN and FETCH.
            """,
        HowToFixIt: """
            Declare the cursor STATIC when it does not need to see rows changed after OPEN.
            """,
        Examples:
        [
            new RuleDocExample(
                Title: "Example",
                NoncompliantSql: """
                    CREATE TABLE dbo.Orders (OrderId INT NOT NULL PRIMARY KEY, Status INT NOT NULL);
                    GO
                    DECLARE orders CURSOR LOCAL DYNAMIC FOR
                        SELECT OrderId FROM dbo.Orders WHERE Status = 1;
                    """,
                NoncompliantExplanation: "The defining query is planned serial.",
                CompliantSql: """
                    CREATE TABLE dbo.Orders (OrderId INT NOT NULL PRIMARY KEY, Status INT NOT NULL);
                    GO
                    DECLARE orders CURSOR LOCAL STATIC FOR
                        SELECT OrderId FROM dbo.Orders WHERE Status = 1;
                    """,
                CompliantExplanation: "A STATIC cursor's population query is free to run in parallel."),
        ]);
}
