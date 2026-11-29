using SilentScan.Core.Reporting.Sarif;

namespace SilentScan.Core.Reporting.RuleDocs.WriteLoss;

internal static class OpenJsonCut
{
    public static string RuleId => SarifRuleCatalog.WriteLossOpenJsonRuleId;

    public static RuleDocContent Content { get; } = new(
        WhyItMatters: """
            A column in the WITH clause of OPENJSON converts the JSON value to its declared type. A string
            longer than the column is cut to fit, with no error.
            """,
        HowToFixIt: """
            Declare the column NVARCHAR(MAX), or long enough for the longest value.
            """,
        Examples:
        [
            new RuleDocExample(
                Title: "A name shredded into a short column",
                NoncompliantSql: """
                    CREATE TABLE dbo.Doc (Body NVARCHAR(MAX) NOT NULL);

                    GO
                    CREATE PROCEDURE dbo.Shred
                    AS
                    BEGIN
                        SELECT j.name FROM dbo.Doc CROSS APPLY OPENJSON(Body) WITH (name NVARCHAR(10)) AS j;
                    END;
                    """,
                NoncompliantExplanation: "A name longer than ten characters is cut.",
                CompliantSql: """
                    CREATE TABLE dbo.Doc (Body NVARCHAR(MAX) NOT NULL);

                    GO
                    CREATE PROCEDURE dbo.Shred
                    AS
                    BEGIN
                        SELECT j.name FROM dbo.Doc CROSS APPLY OPENJSON(Body) WITH (name NVARCHAR(MAX)) AS j;
                    END;
                    """,
                CompliantExplanation: "Every name is returned whole."),
        ]);
}
