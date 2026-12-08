using SilentScan.Core.Predicates;
using SilentScan.Core.Reporting.Sarif;

namespace SilentScan.Core.Reporting.RuleDocs.Tier1;

internal static class SelectiveXmlIndexTypeMismatch
{
    public static string RuleId => SarifRuleCatalog.Tier1RuleId(SargabilityFindingKind.SelectiveXmlIndexTypeMismatch);

    public static RuleDocContent Content { get; } = new(
        WhyItMatters: """
            A selective XML index stores each indexed path with the SQL type declared for it.
            SQL Server answers value() from the index only when the type value() asks for is
            compatible with that declared type. Asking for varchar where the path is indexed as
            nvarchar, for a string where it is a number, or for a decimal with another precision
            or scale makes the engine read the XML of every row instead.
            """,
        HowToFixIt: """
            Ask value() for the type the path is indexed as, and convert afterwards if another
            type is needed.
            """,
        Examples:
        [
            new RuleDocExample(
                Title: "The requested string type differs from the indexed one",
                NoncompliantSql: """
                    CREATE TABLE dbo.Orders (OrderId INT NOT NULL PRIMARY KEY, Doc XML NOT NULL);
                    CREATE SELECTIVE XML INDEX SXI_Orders ON dbo.Orders (Doc)
                        FOR (code = '/order/code' AS SQL NVARCHAR(50));
                    GO
                    SELECT OrderId
                    FROM dbo.Orders
                    WHERE Doc.value('(/order/code)[1]', 'varchar(50)') = 'A1';
                    """,
                NoncompliantExplanation: "The path is indexed as nvarchar, so asking for varchar parses the XML of every row.",
                CompliantSql: """
                    SELECT OrderId
                    FROM dbo.Orders
                    WHERE Doc.value('(/order/code)[1]', 'nvarchar(50)') = N'A1';
                    """,
                CompliantExplanation: "The requested type matches, so the value is read from the selective XML index."),
        ]);
}
