using SilentScan.Core.Reporting.Sarif;

namespace SilentScan.Core.Reporting.RuleDocs.Query;

internal static class ModuleIgnoredSetOption
{
    public static string RuleId => SarifRuleCatalog.ModuleIgnoredSetOptionRuleId;

    public static RuleDocContent Content { get; } = new(
        WhyItMatters: """
            SQL Server binds ANSI_NULLS and QUOTED_IDENTIFIER at module creation time and silently
            ignores SET ANSI_NULLS and SET QUOTED_IDENTIFIER statements placed inside a stored
            procedure, function, or trigger body. No error or warning is raised, so a procedure
            that writes SET ANSI_NULLS OFF before a = NULL comparison still evaluates = NULL as
            UNKNOWN under ANSI_NULLS ON.
            """,
        HowToFixIt: """
            Move SET ANSI_NULLS or SET QUOTED_IDENTIFIER outside the module before CREATE OR ALTER,
            and rewrite = NULL / <> NULL comparisons as IS NULL / IS NOT NULL.
            """,
        Examples:
        [
            new RuleDocExample(
                Title: "SET ANSI_NULLS OFF inside a stored procedure",
                NoncompliantSql: """
                    CREATE PROCEDURE dbo.FindMissing
                    AS
                    BEGIN
                        SET ANSI_NULLS OFF;
                        SELECT Id FROM dbo.Item WHERE ParentId = NULL;
                    END;
                    """,
                NoncompliantExplanation: "SET ANSI_NULLS OFF inside the procedure is silently ignored; ParentId = NULL returns no rows.",
                CompliantSql: """
                    CREATE PROCEDURE dbo.FindMissing
                    AS
                    BEGIN
                        SELECT Id FROM dbo.Item WHERE ParentId IS NULL;
                    END;
                    """,
                CompliantExplanation: "Use IS NULL directly instead of relying on SET ANSI_NULLS OFF inside a module."),
        ]);
}
