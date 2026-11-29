using SilentScan.Core.Reporting.Sarif;

namespace SilentScan.Core.Reporting.RuleDocs.WriteLoss;

internal static class NumericToBit
{
    public static string RuleId => SarifRuleCatalog.WriteLossNumericToBitRuleId;

    public static RuleDocContent Content { get; } = new(
        WhyItMatters: """
            A BIT holds only 0, 1 or NULL. When a number is assigned to a BIT variable or column, SQL
            Server raises no error: zero stays 0 and every other value, including negative numbers and
            fractions, becomes 1. A count of 250 and a count of 1 are stored identically, and the original
            value cannot be recovered. A bitwise AND such as @options & 4 is not reported, because
            reducing it to a flag is its purpose.
            """,
        HowToFixIt: """
            Keep the target numeric if the number matters. If a flag is what is meant, write the
            comparison in the statement, so the reduction is visible to the next reader.
            """,
        Examples:
        [
            new RuleDocExample(
                Title: "A quantity written into a BIT column",
                NoncompliantSql: """
                    CREATE TABLE dbo.Item (Id INT NOT NULL, InStock BIT NOT NULL);

                    GO
                    CREATE PROCEDURE dbo.SetStock (@id INT, @quantity INT)
                    AS
                    BEGIN
                        UPDATE dbo.Item SET InStock = @quantity WHERE Id = @id;
                    END;
                    """,
                NoncompliantExplanation: "@quantity is an INT; InStock is BIT, so every non-zero quantity is silently stored as 1.",
                CompliantSql: """
                    CREATE TABLE dbo.Item (Id INT NOT NULL, InStock BIT NOT NULL);

                    GO
                    CREATE PROCEDURE dbo.SetStock (@id INT, @quantity INT)
                    AS
                    BEGIN
                        UPDATE dbo.Item SET InStock = CASE WHEN @quantity > 0 THEN 1 ELSE 0 END WHERE Id = @id;
                    END;
                    """,
                CompliantExplanation: "The statement now says which quantities count as in stock."),
        ]);
}
