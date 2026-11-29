using SilentScan.Core.Predicates;
using SilentScan.Core.Reporting.Sarif;

namespace SilentScan.Core.Reporting.RuleDocs.QueryAntiPattern;

internal static class ChecksumComparison
{
    public static string RuleId => SarifRuleCatalog.QueryAntiPatternRuleId(QueryAntiPatternFindingKind.ChecksumComparison);

    public static RuleDocContent Content { get; } = new(
        WhyItMatters: """
            CHECKSUM and BINARY_CHECKSUM reduce their input to a 4 byte integer, and different inputs can
            give the same one, including inputs as close as two strings that differ by one hyphen. Comparing
            checksums in place of values therefore treats some different values as equal. Used for change
            detection, a changed row is skipped with no error.
            """,
        HowToFixIt: """
            Compare the values themselves. A checksum can narrow the candidates first, as long as the values
            are compared afterwards.
            """,
        Examples:
        [
            new RuleDocExample(
                Title: "Change detection by checksum",
                NoncompliantSql: """
                    CREATE PROCEDURE dbo.Apply (@old NVARCHAR(100), @new NVARCHAR(100))
                    AS
                    BEGIN
                        IF CHECKSUM(@old) <> CHECKSUM(@new)
                            SELECT 'changed';
                    END;
                    """,
                NoncompliantExplanation: "Two different values with the same checksum are reported as unchanged.",
                CompliantSql: """
                    CREATE PROCEDURE dbo.Apply (@old NVARCHAR(100), @new NVARCHAR(100))
                    AS
                    BEGIN
                        IF @old <> @new
                            SELECT 'changed';
                    END;
                    """,
                CompliantExplanation: "The values are compared directly."),
        ]);
}
