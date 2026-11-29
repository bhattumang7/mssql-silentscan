using SilentScan.Core.Reporting.Sarif;

namespace SilentScan.Core.Reporting.RuleDocs.WriteLoss;

internal static class JsonValueNull
{
    public static string RuleId => SarifRuleCatalog.WriteLossJsonValueNullRuleId;

    public static RuleDocContent Content { get; } = new(
        WhyItMatters: """
            JSON_VALUE returns NVARCHAR(4000). In the default lax mode a longer value is not cut and raises
            no error: the function returns NULL, which looks the same as a missing property.
            """,
        HowToFixIt: """
            Read the property with OPENJSON into an NVARCHAR(MAX) column.
            """,
        Examples:
        [
            new RuleDocExample(
                Title: "A long property read with JSON_VALUE",
                NoncompliantSql: """
                    CREATE TABLE dbo.Doc (Body NVARCHAR(MAX) NOT NULL);

                    GO
                    CREATE PROCEDURE dbo.Show
                    AS
                    BEGIN
                        SELECT JSON_VALUE(Body, '$.text') FROM dbo.Doc;
                    END;
                    """,
                NoncompliantExplanation: "A text longer than 4000 characters comes back as NULL.",
                CompliantSql: """
                    CREATE TABLE dbo.Doc (Body NVARCHAR(MAX) NOT NULL);

                    GO
                    CREATE PROCEDURE dbo.Show
                    AS
                    BEGIN
                        SELECT j.[text] FROM dbo.Doc CROSS APPLY OPENJSON(Body) WITH ([text] NVARCHAR(MAX) '$.text') AS j;
                    END;
                    """,
                CompliantExplanation: "The column has no length limit."),
        ]);
}
