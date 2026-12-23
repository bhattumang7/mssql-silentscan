using SilentScan.Core.Predicates;
using SilentScan.Core.Reporting.Sarif;

namespace SilentScan.Core.Reporting.RuleDocs.QueryAntiPattern;

internal static class TableVariablePspSkip
{
    public static string RuleId => SarifRuleCatalog.QueryAntiPatternRuleId(QueryAntiPatternFindingKind.TableVariablePspSkip);

    public static RuleDocContent Content { get; } = new(
        WhyItMatters: "A statement that compares an indexed or otherwise histogrammed column to a parameter with equality, on a table of at least 100000 rows, is given Parameter Sensitive Plan variants at database compatibility level 160 or later for SELECT, and 170 or later for data modification. The identical statement forfeits them when it also reads a table-valued parameter or a declared table variable as a table source, directly or through a join, so one cached plan has to serve every parameter value. Plan variants are only built where the histogram's most frequent value has at least 100000 times the rows of its least frequent one. A histogram the scan has read that falls short of this suppresses the finding; without a histogram it is still reported. The confidence is low. Statements using a local variable, OPTION (RECOMPILE), an OPTIMIZE FOR hint, a range comparison or a table below the row floor get no plan variants either way and are not reported.",
        HowToFixIt: "Move the PSP-sensitive statement into a procedure or function that reads no table variable in that statement, or use a different data-passing design when PSP plan variants are required.",
        Examples:
        [
            new RuleDocExample(
                Title: "Reading a table-valued parameter as a table source loses PSP for that statement",
                NoncompliantSql: """
                    ALTER DATABASE CURRENT SET COMPATIBILITY_LEVEL = 170;
                    GO
                    CREATE TYPE dbo.IdList AS TABLE (Id int NOT NULL PRIMARY KEY);
                    GO
                    CREATE PROCEDURE dbo.FindOrders
                        @CustomerId int,
                        @Ids dbo.IdList READONLY
                    AS
                    SELECT o.* FROM dbo.Orders o JOIN @Ids i ON i.Id = o.CustomerId WHERE o.CustomerId = @CustomerId;
                    """,
                NoncompliantExplanation: "This statement reads @Ids as a join source, so it cannot receive PSP plan variants even though its predicate on CustomerId would otherwise qualify.",
                CompliantSql: """
                    ALTER DATABASE CURRENT SET COMPATIBILITY_LEVEL = 170;
                    GO
                    CREATE TYPE dbo.IdList AS TABLE (Id int NOT NULL PRIMARY KEY);
                    GO
                    CREATE PROCEDURE dbo.FindOrders
                        @CustomerId int,
                        @Ids dbo.IdList READONLY
                    AS
                    SELECT * FROM dbo.Orders WHERE CustomerId = @CustomerId;
                    """,
                CompliantExplanation: "This statement never reads @Ids as a table source, so PSP remains available for it even though the procedure still declares the table-valued parameter.",
                RequiresLatestEngine: true),
        ]);
}
