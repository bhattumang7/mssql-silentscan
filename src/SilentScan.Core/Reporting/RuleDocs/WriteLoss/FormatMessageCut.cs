using SilentScan.Core.Reporting.Sarif;

namespace SilentScan.Core.Reporting.RuleDocs.WriteLoss;

internal static class FormatMessageCut
{
    public static string RuleId => SarifRuleCatalog.WriteLossFormatMessageRuleId;

    public static RuleDocContent Content { get; } = new(
        WhyItMatters: """
            FORMATMESSAGE returns at most 2047 characters. A longer result raises no error: it is cut, and the
            last three characters become dots.
            """,
        HowToFixIt: """
            Join the text with + or CONCAT into an NVARCHAR(MAX) value.
            """,
        Examples:
        [
            new RuleDocExample(
                Title: "A long body formatted into a message",
                NoncompliantSql: """
                    CREATE TABLE dbo.Doc (Body NVARCHAR(MAX) NOT NULL);

                    GO
                    CREATE PROCEDURE dbo.Show
                    AS
                    BEGIN
                        SELECT FORMATMESSAGE(N'Body: %s', Body) FROM dbo.Doc;
                    END;
                    """,
                NoncompliantExplanation: "A body longer than the limit is cut.",
                CompliantSql: """
                    CREATE TABLE dbo.Doc (Body NVARCHAR(MAX) NOT NULL);

                    GO
                    CREATE PROCEDURE dbo.Show
                    AS
                    BEGIN
                        SELECT N'Body: ' + Body FROM dbo.Doc;
                    END;
                    """,
                CompliantExplanation: "The whole body is returned."),
        ]);
}
