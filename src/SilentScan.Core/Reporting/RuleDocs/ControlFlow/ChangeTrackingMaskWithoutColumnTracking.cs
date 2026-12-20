using SilentScan.Core.Predicates;
using SilentScan.Core.Reporting.Sarif;

namespace SilentScan.Core.Reporting.RuleDocs.ControlFlow;

internal static class ChangeTrackingMaskWithoutColumnTracking
{
    public static string RuleId => SarifRuleCatalog.ControlFlowRiskRuleId(ControlFlowRiskFindingKind.ChangeTrackingMaskWithoutColumnTracking);

    public static RuleDocContent Content { get; } = new(
        WhyItMatters: """
            A table tracked without `TRACK_COLUMNS_UPDATED` records that a row changed, not which columns did. `SYS_CHANGE_COLUMNS` is then NULL, and
            `CHANGE_TRACKING_IS_COLUMN_IN_MASK` reports 1 for every column, so sync logic copies or reacts to columns that never changed.
            """,
        HowToFixIt: """
            Turn on `TRACK_COLUMNS_UPDATED` for the table, or compare old and new values.
            """,
        Examples:
        [
            new RuleDocExample(
                Title: "Testing a column mask that was never recorded",
                NoncompliantSql: """
                    ALTER TABLE dbo.Items ENABLE CHANGE_TRACKING;
                    GO
                    SELECT c.Id,
                        CHANGE_TRACKING_IS_COLUMN_IN_MASK(COLUMNPROPERTY(OBJECT_ID('dbo.Items'), 'Price', 'ColumnId'), c.SYS_CHANGE_COLUMNS)
                    FROM CHANGETABLE(CHANGES dbo.Items, 0) AS c;
                    """,
                NoncompliantExplanation: "Every updated row reports that Price changed.",
                CompliantSql: """
                    ALTER TABLE dbo.Items ENABLE CHANGE_TRACKING WITH (TRACK_COLUMNS_UPDATED = ON);
                    GO
                    SELECT c.Id,
                        CHANGE_TRACKING_IS_COLUMN_IN_MASK(COLUMNPROPERTY(OBJECT_ID('dbo.Items'), 'Price', 'ColumnId'), c.SYS_CHANGE_COLUMNS)
                    FROM CHANGETABLE(CHANGES dbo.Items, 0) AS c;
                    """,
                CompliantExplanation: "Only rows whose Price was written report it."),
        ]);
}
