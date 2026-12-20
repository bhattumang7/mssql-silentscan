using SilentScan.Core.Predicates;
using SilentScan.Core.Reporting.Sarif;

namespace SilentScan.Core.Reporting.RuleDocs.ForcedSerial;

internal static class SelfReferencingLobModification
{
    public static string RuleId => SarifRuleCatalog.ForcedSerialRuleId(ForcedSerialFindingKind.SelfReferencingLobModification);

    public static RuleDocContent Content { get; } = new(
        WhyItMatters: """
            A statement that reads the table it is changing protects itself with a spool. When large object
            data is removed or rewritten, that protection keeps the plan on one thread.
            """,
        HowToFixIt: """
            Stage the keys in a temporary table, then change the table from it.
            """,
        Examples:
        [
            new RuleDocExample(
                Title: "Delete driven by the same table",
                NoncompliantSql: """
                    DELETE FROM dbo.Documents WHERE Version < (SELECT AVG(Version) FROM dbo.Documents);
                    """,
                NoncompliantExplanation: "Documents has an NVARCHAR(MAX) body, so the delete runs serial.",
                CompliantSql: """
                    DECLARE @cut INT = (SELECT AVG(Version) FROM dbo.Documents);
                    DELETE FROM dbo.Documents WHERE Version < @cut;
                    """,
                CompliantExplanation: "The delete no longer reads its own table."),
        ]);
}
