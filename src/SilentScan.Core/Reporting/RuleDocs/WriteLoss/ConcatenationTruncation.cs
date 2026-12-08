using SilentScan.Core.Reporting.Sarif;

namespace SilentScan.Core.Reporting.RuleDocs.WriteLoss;

internal static class ConcatenationTruncation
{
    public static string RuleId => SarifRuleCatalog.WriteLossConcatenationTruncationRuleId;

    public static RuleDocContent Content { get; } = new(
        WhyItMatters: """
            The result of joining strings takes its type from the parts, not from the target. When
            no part is a MAX type, the result is at most 8000 characters, or 4000 for Unicode, and
            anything past that limit is dropped with no error. This happens even when the result is
            assigned to VARCHAR(MAX) or NVARCHAR(MAX), which is why it surprises: the target looks
            large enough. +, CONCAT, CONCAT_WS, STUFF and REPLICATE all behave this way. Dynamic SQL built from
            several long variables is a common place for it, and the statement that runs is then
            missing its end.
            """,
        HowToFixIt: """
            Convert the first operand to VARCHAR(MAX) or NVARCHAR(MAX), so that every step of the
            concatenation is a MAX value.
            """,
        Examples:
        [
            new RuleDocExample(
                Title: "Dynamic SQL joined from long variables",
                NoncompliantSql: """
                    CREATE PROCEDURE dbo.Build (@columns VARCHAR(8000), @filter VARCHAR(8000))
                    AS
                    BEGIN
                        DECLARE @sql VARCHAR(MAX);
                        SET @sql = @columns + @filter;
                        SELECT @sql;
                    END;
                    """,
                NoncompliantExplanation: "Neither part is a MAX type, so the joined text is cut at 8000 characters before it reaches @sql.",
                CompliantSql: """
                    CREATE PROCEDURE dbo.Build (@columns VARCHAR(8000), @filter VARCHAR(8000))
                    AS
                    BEGIN
                        DECLARE @sql VARCHAR(MAX);
                        SET @sql = CAST(@columns AS VARCHAR(MAX)) + @filter;
                        SELECT @sql;
                    END;
                    """,
                CompliantExplanation: "The first operand is a MAX value, so the whole result is."),
        ]);
}
