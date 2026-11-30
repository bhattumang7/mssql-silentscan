using SilentScan.Core.Reporting.Sarif;

namespace SilentScan.Core.Reporting.RuleDocs.WriteLoss;

internal static class LengthTruncation
{
    public static string RuleId => SarifRuleCatalog.WriteLossLengthTruncationRuleId;

    public static RuleDocContent Content { get; } = new(
        WhyItMatters: """
            VARCHAR/NVARCHAR/CHAR/NCHAR and BINARY/VARBINARY are all bounded by a declared length.
            When a value from a longer variable is assigned into a shorter one with a plain SET or
            SELECT, SQL Server does not raise an error. It silently keeps only the leading
            characters/bytes that fit and discards the rest. The same happens to a MAX value, to a
            binary value assigned into a string variable, and to a date or time value assigned into
            a string variable shorter than its text form.

            A string variable under a UTF-8 collation counts its declared length in bytes, so an NCHAR
            or NVARCHAR value with characters outside ASCII can be cut even when it has no more
            characters than the declared length. This applies to variables in a database whose
            default collation is UTF-8.

            A fixed-size value behaves the same way against a shorter binary target. An integer,
            money or uniqueidentifier value assigned to a BINARY or VARBINARY variable or column
            that is too short for it loses bytes with no error, whatever ANSI_WARNINGS is set to. So
            does a longer binary value assigned to an integer, money or uniqueidentifier target.

            Two kinds of value are changed in a column just as in a variable, whatever
            ANSI_WARNINGS is set to. A date or time value written to a string shorter than its text
            is cut off. A TINYINT, SMALLINT or INT whose digits do not fit a CHAR or VARCHAR is
            stored as a single '*'.

            A CAST or CONVERT to CHAR, VARCHAR, NCHAR or NVARCHAR written without a length means
            a length of 30. A longer variable or column converted that way is cut to its first 30
            characters with no error. A variable is reported only where something in the database can
            give it a longer value: an assignment in the module or an argument from a calling module.
            One compared with a numeric column is being used as a number and is not reported.

            Inserting or updating a table column with a value longer than its declared length
            normally raises an error ("String or binary data would be truncated"), which this rule
            leaves to the engine. Under SET ANSI_WARNINGS OFF that error is not raised and the
            column receives the shortened value, so column writes are reported where that setting
            is in effect on every path to the statement.

            A scalar function's RETURN is the same kind of assignment: the returned value is
            converted to the function's declared RETURNS type, so a longer value is cut to the
            declared length with no error and the caller receives the shortened result. A parameter's
            default value is converted the same way when the procedure runs without that argument.

            The same narrowing happening across a stored procedure call boundary instead - a
            parameter passed in, or an OUTPUT parameter's final value copied back to the caller -
            is tracked separately under the call-graph argument-type-mismatch rule, since that
            mismatch is only decidable by resolving the call site against the callee's own
            `sys.parameters` declaration rather than from a single routine's own text.
            """,
        HowToFixIt: """
            Declare the receiving variable with a length at least as long as the source it's
            assigned from, so nothing is silently cut off. If a shorter value is genuinely
            intended, make that explicit with LEFT() or SUBSTRING() at the assignment site, so a
            reader sees the truncation as a deliberate decision rather than an invisible consequence
            of the variable's declared length.
            """,
        Examples:
        [
            new RuleDocExample(
                Title: "A wider variable's value copied into a narrower one",
                NoncompliantSql: """
                    CREATE PROCEDURE dbo.BuildReference AS
                    BEGIN
                        DECLARE @Reference VARCHAR(10) = 'REF-000123';
                        DECLARE @CallerReference VARCHAR(3);
                        SET @CallerReference = @Reference;
                    END;
                    """,
                NoncompliantExplanation: "@Reference holds a 10-character value; assigning it into @CallerReference VARCHAR(3) silently keeps only 'REF' and drops the rest, with no error.",
                CompliantSql: """
                    CREATE PROCEDURE dbo.BuildReference AS
                    BEGIN
                        DECLARE @Reference VARCHAR(10) = 'REF-000123';
                        DECLARE @CallerReference VARCHAR(10);
                        SET @CallerReference = @Reference;
                    END;
                    """,
                CompliantExplanation: "@CallerReference is now declared with the same length as @Reference, so the full value survives the assignment."),
        ]);
}
