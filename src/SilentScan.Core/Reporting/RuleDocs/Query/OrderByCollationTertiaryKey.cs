using SilentScan.Core.Reporting.Sarif;

namespace SilentScan.Core.Reporting.RuleDocs.Query;

internal static class OrderByCollationTertiaryKey
{
    public static string RuleId => SarifRuleCatalog.OrderByCollationTertiaryKeyRuleId;

    public static RuleDocContent Content { get; } = new(
        WhyItMatters: """
            When an ORDER BY key is a char or varchar column under certain SQL collations, SQL Server
            adds a second, hidden sort key to the query: tertiary_weights(column), a varbinary value
            computed per row, with the same direction as the key you wrote. The collations affected
            are the SQL collations whose sort order carries the tertiary flag: every Pref collation,
            the accent-insensitive SQL collations such as SQL_Latin1_General_CP1_CI_AI, and many of
            the SQL code-page collations (CP1250, CP1251, CP1253, CP1254, CP1256, CP1257, among
            others). SQL_Latin1_General_CP1_CI_AS, the common default, does not carry the flag, and
            neither does any Windows collation. nchar and nvarchar columns are not affected.

            An index on the column stores the rows ordered by the column alone, so it cannot deliver
            the order (column, tertiary_weights(column)). The plan therefore reads the index with a
            Compute Scalar that evaluates tertiary_weights for every row and puts a Sort on top of it
            (a TopN Sort under TOP, OFFSET and FETCH), where the same query under a collation without
            the flag reads the index in order and, under TOP, stops after n rows. The Sort needs a
            memory grant, blocks until its whole input is read, and can spill to tempdb.

            The extra key is only added to a plain ORDER BY. It is not added under SELECT DISTINCT or
            for the ORDER BY inside an OVER clause, and it is not added when ORDER BY names a COLLATE
            clause that picks a collation without the flag.

            How much this costs depends on how many rows are sorted, which a development database
            cannot show: a few hundred rows sort in no measurable time, millions do not.
            """,
        HowToFixIt: """
            Where the order is needed on a large table, change the column to a collation without the
            tertiary flag, or to a Windows collation, or to nvarchar, and rebuild the indexes on it.
            When the number of rows sorted stays small, accept the Sort.
            """,
        Examples:
        [
            new RuleDocExample(
                Title: "Paging by an indexed name column under a Pref collation",
                NoncompliantSql: """
                    CREATE TABLE dbo.Customer
                    (
                        CustomerId INT NOT NULL PRIMARY KEY,
                        Name VARCHAR(100) COLLATE SQL_Latin1_General_Pref_CP1_CI_AS NOT NULL
                    );
                    CREATE INDEX IX_Customer_Name ON dbo.Customer (Name);

                    SELECT TOP (20) Name FROM dbo.Customer ORDER BY Name;
                    """,
                NoncompliantExplanation: "The ORDER BY gets a hidden tertiary_weights(Name) key, so IX_Customer_Name cannot deliver the order: the plan scans the whole index and runs a TopN Sort instead of reading the first 20 rows in order.",
                CompliantSql: """
                    CREATE TABLE dbo.Customer
                    (
                        CustomerId INT NOT NULL PRIMARY KEY,
                        Name VARCHAR(100) COLLATE SQL_Latin1_General_CP1_CI_AS NOT NULL
                    );
                    CREATE INDEX IX_Customer_Name ON dbo.Customer (Name);

                    SELECT TOP (20) Name FROM dbo.Customer ORDER BY Name;
                    """,
                CompliantExplanation: "A collation without the tertiary flag adds no hidden key, so the query reads IX_Customer_Name in order and stops after 20 rows."),
        ]);
}
