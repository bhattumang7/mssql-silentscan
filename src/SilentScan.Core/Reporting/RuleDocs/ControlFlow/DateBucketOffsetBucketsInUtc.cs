using SilentScan.Core.Predicates;
using SilentScan.Core.Reporting.Sarif;

namespace SilentScan.Core.Reporting.RuleDocs.ControlFlow;

internal static class DateBucketOffsetBucketsInUtc
{
    public static string RuleId => SarifRuleCatalog.ControlFlowRiskRuleId(ControlFlowRiskFindingKind.DateBucketOffsetBucketsInUtc);

    public static RuleDocContent Content { get; } = new(
        WhyItMatters: """
            `DATE_BUCKET` rounds a `datetimeoffset` in UTC.
            """,
        HowToFixIt: """
            Cast to `datetime2` first.
            """,
        Examples:
        [
            new RuleDocExample(
                Title: "Daily bucket",
                NoncompliantSql: """
                    DECLARE @d datetimeoffset = '2026-03-01 01:00 +05:00';
                    SELECT DATE_BUCKET(day, 1, @d);
                    """,
                NoncompliantExplanation: "The row falls on February 28.",
                CompliantSql: """
                    DECLARE @d datetimeoffset = '2026-03-01 01:00 +05:00';
                    SELECT DATE_BUCKET(day, 1, CAST(@d AS datetime2));
                    """,
                CompliantExplanation: "The local date is used."),
        ]);
}
