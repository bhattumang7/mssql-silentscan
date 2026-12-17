using SilentScan.Core.Reporting.Sarif;

namespace SilentScan.Core.Reporting.RuleDocs.Query;

internal static class VariableAccumulationOrderByExpression
{
    public static string RuleId => SarifRuleCatalog.VariableAccumulationOrderByExpressionRuleId;

    public static RuleDocContent Content { get; } = new(
        WhyItMatters: """
            A SELECT that assigns a variable from an expression that reads the same variable, such
            as SELECT @list = @list + name FROM t ORDER BY name, builds its value one row at a time
            in the order of the ORDER BY. SQL Server does not document this pattern as supported,
            but it works as expected when the ORDER BY is a plain column: the plan sorts the rows
            first and the assignment runs on the sorted rows.

            When the ORDER BY is an expression, the engine adds the expression to the same compute
            scalar that holds the assignment. It can move the Sort below that compute scalar only
            when it can map the sort key back to an input column, and it can do that for a small
            set of shapes: a column, a column plus, minus or times a positive constant, and a
            lossless conversion of a column. For anything else, such as UPPER(name), a division or
            modulo, a constant minus a column, an operation between two columns, a concatenation
            of strings, a multiplication by zero or a negative constant, a unary minus or a CASE
            expression, the Sort stays above the compute scalar. The assignment is then computed
            for every row before the sort, every row sees the variable's starting value, and the
            variable ends up holding only the last sorted row's contribution. No error or warning
            is raised, and the result looks plausible.

            The rule fires only on a SELECT over one ordinary table, without TOP, DISTINCT,
            GROUP BY, window functions or subqueries, where no WHERE condition refers to the
            ordered column and the table has no computed column that an index could serve the
            order from.
            """,
        HowToFixIt: """
            Order by a plain column, or compute the ordering value in a derived table first and
            accumulate from its sorted output, or avoid the row-by-row assignment: STRING_AGG with
            WITHIN GROUP (ORDER BY ...) builds an ordered list with a documented guarantee.
            """,
        Examples:
        [
            new RuleDocExample(
                Title: "Building a list in the order of an expression",
                NoncompliantSql: """
                    CREATE TABLE dbo.Tag (TagId INT NOT NULL PRIMARY KEY, Name VARCHAR(20) NOT NULL);

                    DECLARE @list VARCHAR(200) = '';
                    SELECT @list = @list + Name
                    FROM dbo.Tag
                    ORDER BY UPPER(Name);
                    """,
                NoncompliantExplanation: "The ORDER BY expression UPPER(Name) cannot be mapped back to the column, so the Sort runs after the assignment: @list ends up holding only the last name, not the concatenation of all of them.",
                CompliantSql: """
                    DECLARE @list VARCHAR(200);
                    SELECT @list = STRING_AGG(Name, '') WITHIN GROUP (ORDER BY UPPER(Name))
                    FROM dbo.Tag;
                    """,
                CompliantExplanation: "STRING_AGG with WITHIN GROUP states the order as part of the aggregate, so every row contributes in the order requested."),
        ]);
}
