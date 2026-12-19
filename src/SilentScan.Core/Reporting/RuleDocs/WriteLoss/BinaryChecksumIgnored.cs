using SilentScan.Core.Reporting.Sarif;

namespace SilentScan.Core.Reporting.RuleDocs.WriteLoss;

internal static class BinaryChecksumIgnored
{
    public static string RuleId => SarifRuleCatalog.WriteLossBinaryChecksumIgnoredRuleId;

    public static RuleDocContent Content { get; } = new(
        WhyItMatters: """
            BINARY_CHECKSUM skips arguments of the types xml, text, ntext and image. Two rows that differ only
            in such a column get the same checksum, so change detection built on it misses the change, with no
            error.
            """,
        HowToFixIt: """
            Convert the argument to NVARCHAR(MAX) or VARBINARY(MAX), or use HASHBYTES over the converted value.
            """,
        Examples:
        [
            new RuleDocExample(
                Title: "Detecting changes to an XML document",
                NoncompliantSql: """
                    CREATE TABLE dbo.Orders (Id INT NOT NULL, Doc XML NOT NULL);
                    GO
                    SELECT BINARY_CHECKSUM(Id, Doc) FROM dbo.Orders;
                    """,
                NoncompliantExplanation: "Editing the document does not change the checksum.",
                CompliantSql: """
                    CREATE TABLE dbo.Orders (Id INT NOT NULL, Doc XML NOT NULL);
                    GO
                    SELECT BINARY_CHECKSUM(Id, CONVERT(NVARCHAR(MAX), Doc)) FROM dbo.Orders;
                    """,
                CompliantExplanation: "The document content takes part in the checksum."),
        ]);
}
