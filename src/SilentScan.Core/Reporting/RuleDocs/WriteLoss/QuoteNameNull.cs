using SilentScan.Core.Reporting.Sarif;

namespace SilentScan.Core.Reporting.RuleDocs.WriteLoss;

internal static class QuoteNameNull
{
    public static string RuleId => SarifRuleCatalog.WriteLossQuoteNameNullRuleId;

    public static RuleDocContent Content { get; } = new(
        WhyItMatters: """
            QUOTENAME is built for identifiers and accepts at most 128 characters. Given anything longer it
            raises no error and returns NULL. A NULL then spreads: dynamic SQL concatenated with it becomes
            NULL as a whole, and executing a NULL string does nothing.

            A variable is reported only where an assignment in the module or an argument from a
            calling module can give it a longer value.
            """,
        HowToFixIt: """
            Declare identifier values as SYSNAME. To quote longer text, double the quote characters with
            REPLACE and add the delimiters yourself.
            """,
        Examples:
        [
            new RuleDocExample(
                Title: "A long value quoted into dynamic SQL",
                NoncompliantSql: """
                    CREATE PROCEDURE dbo.Search (@term NVARCHAR(500))
                    AS
                    BEGIN
                        DECLARE @sql NVARCHAR(MAX) = N'SELECT ' + QUOTENAME(@term, '''') + N';';
                        EXEC (@sql);
                    END;
                    """,
                NoncompliantExplanation: "A term longer than 128 characters makes @sql NULL, so nothing runs and no error is raised.",
                CompliantSql: """
                    CREATE PROCEDURE dbo.Search (@term NVARCHAR(500))
                    AS
                    BEGIN
                        DECLARE @sql NVARCHAR(MAX) = N'SELECT N''' + REPLACE(@term, N'''', N'''''') + N''';';
                        EXEC (@sql);
                    END;
                    """,
                CompliantExplanation: "REPLACE has no 128 character limit."),
        ]);
}
