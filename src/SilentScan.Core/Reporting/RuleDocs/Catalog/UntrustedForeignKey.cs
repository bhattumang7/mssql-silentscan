using SilentScan.Core.Reporting.Sarif;

namespace SilentScan.Core.Reporting.RuleDocs.Catalog;

internal static class UntrustedForeignKey
{
    public static string RuleId => SarifRuleCatalog.UntrustedForeignKeyRuleId;

    public static RuleDocContent Content { get; } = new(
        WhyItMatters: """
            A foreign key is trusted when the engine has verified that every existing row has a
            parent. Adding a key with `WITH NOCHECK`, or loading rows while its checking is off, leaves
            it untrusted (`sys.foreign_keys.is_not_trusted = 1`), and a key declared
            `NOT FOR REPLICATION` stays untrusted even after it is verified.

            Only a trusted key lets the optimizer remove a join it can prove redundant. Checked on SQL
            Server 2022 and 2025: for `SELECT c.Id FROM dbo.Child AS c JOIN dbo.Parent AS p ON p.K = c.K`
            the plan reads only the child when the key is trusted, and reads the parent as well when it
            is not. The same holds for a disabled key, which is not reported here because it is openly
            off.

            A trusted key on a single column lets the optimizer remove an inner join to the parent. A
            trusted key on several columns never does: an inner join to the parent stays in the plan
            either way, and only an `EXISTS` or `IN` against the parent, written with the key's columns
            in the order the key declares them, is removed. Keys on or against a ledger table are never
            used for removal. For a key on several columns the finding therefore costs only those
            `EXISTS` and `IN` forms.
            """,
        HowToFixIt: """
            Check the existing rows and make the key trusted:
            `ALTER TABLE dbo.Child WITH CHECK CHECK CONSTRAINT FK_Child_Parent;`. If the key is declared
            NOT FOR REPLICATION and replication does not need it, drop that option.
            """,
        Examples:
        [
            new RuleDocExample(
                Title: "A foreign key added with NOCHECK",
                NoncompliantSql: """
                    CREATE TABLE dbo.Parent (K INT NOT NULL PRIMARY KEY);
                    CREATE TABLE dbo.Child (Id INT NOT NULL PRIMARY KEY, K INT NOT NULL);
                    ALTER TABLE dbo.Child WITH NOCHECK ADD CONSTRAINT FK_Child_Parent FOREIGN KEY (K) REFERENCES dbo.Parent (K);
                    """,
                NoncompliantExplanation: "WITH NOCHECK leaves FK_Child_Parent untrusted, so joins to dbo.Parent that read none of its columns stay in the plan.",
                CompliantSql: """
                    CREATE TABLE dbo.Parent (K INT NOT NULL PRIMARY KEY);
                    CREATE TABLE dbo.Child (Id INT NOT NULL PRIMARY KEY, K INT NOT NULL);
                    ALTER TABLE dbo.Child ADD CONSTRAINT FK_Child_Parent FOREIGN KEY (K) REFERENCES dbo.Parent (K);
                    """,
                CompliantExplanation: "The key is verified when it is added, so it is trusted and the optimizer can remove a redundant join to the parent."),
        ]);
}
