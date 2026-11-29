using SilentScan.Core.Reporting.Sarif;

namespace SilentScan.Core.Reporting.RuleDocs.WriteLoss;

internal static class StrOutput
{
    public static string RuleId => SarifRuleCatalog.WriteLossStrOutputRuleId;

    public static RuleDocContent Content { get; } = new(
        WhyItMatters: """
            STR returns a fixed width string, 10 characters unless a length is given. A number whose integer
            part does not fit is returned as asterisks, with no error. STR also converts its input to a
            floating point number, so a value with more than about 15 digits comes back rounded.
            """,
        HowToFixIt: """
            Use CONVERT to a character type long enough for the number, and pad it if the width matters.
            """,
        Examples:
        [
            new RuleDocExample(
                Title: "A large identifier formatted with STR",
                NoncompliantSql: """
                    CREATE PROCEDURE dbo.Show (@id BIGINT)
                    AS
                    BEGIN
                        SELECT STR(@id);
                    END;
                    """,
                NoncompliantExplanation: "An identifier of more than 10 digits is returned as asterisks.",
                CompliantSql: """
                    CREATE PROCEDURE dbo.Show (@id BIGINT)
                    AS
                    BEGIN
                        SELECT CONVERT(VARCHAR(20), @id);
                    END;
                    """,
                CompliantExplanation: "Every digit is kept."),
        ]);
}
