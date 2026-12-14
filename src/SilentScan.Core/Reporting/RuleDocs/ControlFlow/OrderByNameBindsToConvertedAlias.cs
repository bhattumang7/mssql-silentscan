using SilentScan.Core.Predicates;
using SilentScan.Core.Reporting.Sarif;

namespace SilentScan.Core.Reporting.RuleDocs.ControlFlow;

internal static class OrderByNameBindsToConvertedAlias
{
    public static string RuleId => SarifRuleCatalog.ControlFlowRiskRuleId(ControlFlowRiskFindingKind.OrderByNameBindsToConvertedAlias);

    public static RuleDocContent Content { get; } = new(
        WhyItMatters: """
            In the `ORDER BY` of a query, a bare name is matched against the names of the select list
            first and only then against the columns of the `FROM` sources. When the select list holds
            `CONVERT(VARCHAR(10), OrderedOn, 103) AS OrderedOn`, `ORDER BY OrderedOn` therefore sorts
            by that text, `31/12/2023` before `05/01/2024` before `01/02/2024`, and not by the date
            column of the same name. With `TOP` or `OFFSET ... FETCH` the wrong rows are returned,
            and without them the result simply comes back in a wrong order, with no error.

            The same happens whenever the select alias is an expression of the column that does not
            keep the column's order. `CAST(Quantity AS VARCHAR(10)) AS Quantity` sorts `1`, `10`, `2`,
            and `-Quantity AS Quantity` sorts the largest quantity first.

            The rule reports a bare `ORDER BY` name that equals the alias of an expression of the
            column of that same name that does not keep its order: a number converted to text with
            `CAST` or `CONVERT`, a negation, a subtraction from a constant, a multiplication or
            division by a negative constant, or a multiplication by zero. Adding a constant,
            multiplying or dividing by a positive constant, and converting to a wider numeric type keep
            the order and are not reported. It also reports a `CAST`, `CONVERT` or `FORMAT` of a date
            or time column to text whose format does not sort like the date: day or month first styles such as 101 or 103, month name styles such as 0,
            100, 106 and 109, and the default text of `DATETIME` and `SMALLDATETIME`. Year-first
            fixed-width styles (20, 21, 23, 25, 102, 111, 112, 120, 121, 126, 127) and the default text
            of `DATE`, `DATETIME2` and `DATETIMEOFFSET` sort like the date and are not reported. Queries
            with `DISTINCT` or `GROUP BY` are not reported, because a qualified column is not allowed
            there.
            """,
        HowToFixIt: """
            Qualify the name with the table or alias in the `FROM` clause (`ORDER BY o.OrderedOn`) so
            it sorts by the column, or give the converted value another alias and keep sorting by the
            column.
            """,
        Examples:
        [
            new RuleDocExample(
                Title: "Order by a date that was converted to day-first text",
                NoncompliantSql: """
                    CREATE TABLE dbo.Orders (OrderId INT NOT NULL, OrderedOn DATE NOT NULL);
                    SELECT TOP (10) OrderId, CONVERT(VARCHAR(10), OrderedOn, 103) AS OrderedOn
                    FROM dbo.Orders
                    ORDER BY OrderedOn DESC;
                    """,
                NoncompliantExplanation: "ORDER BY OrderedOn sorts the dd/mm/yyyy text, so TOP (10) returns the orders with the largest day of month instead of the latest dates.",
                CompliantSql: """
                    SELECT TOP (10) OrderId, CONVERT(VARCHAR(10), OrderedOn, 103) AS OrderedOn
                    FROM dbo.Orders AS o
                    ORDER BY o.OrderedOn DESC;
                    """,
                CompliantExplanation: "The qualified name sorts by the date column, not by the converted text."),
            new RuleDocExample(
                Title: "Order by a number that was negated",
                NoncompliantSql: """
                    CREATE TABLE dbo.Lines (LineId INT NOT NULL, Quantity INT NOT NULL);
                    SELECT TOP (10) LineId, -Quantity AS Quantity
                    FROM dbo.Lines
                    ORDER BY Quantity;
                    """,
                NoncompliantExplanation: "ORDER BY Quantity sorts the negated values, so TOP (10) returns the lines with the largest quantities first.",
                CompliantSql: """
                    SELECT TOP (10) LineId, -Quantity AS Quantity
                    FROM dbo.Lines AS l
                    ORDER BY l.Quantity;
                    """,
                CompliantExplanation: "The qualified name sorts by the column, not by the negated alias."),
        ]);
}
