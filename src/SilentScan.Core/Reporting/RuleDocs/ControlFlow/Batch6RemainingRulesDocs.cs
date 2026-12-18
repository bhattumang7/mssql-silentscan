namespace SilentScan.Core.Reporting.RuleDocs.ControlFlow;

internal static class Batch6RemainingRulesDocs
{
    public static RuleDocContent EomonthNullMonthAsZero { get; } = new(
        WhyItMatters: """
            Passing NULL as the second argument of EOMONTH(start_date, NULL) does not return NULL: SQL Server treats the
            omitted/NULL month offset as 0 and returns the end of start_date's own month.
            """,
        HowToFixIt: "Guard with CASE WHEN @months IS NOT NULL THEN EOMONTH(start_date, @months) END or pass a non-null integer.",
        Examples:
        [
            new RuleDocExample(
                Title: "EOMONTH with NULL month_to_add",
                NoncompliantSql: "SELECT EOMONTH('2026-03-15', NULL);",
                NoncompliantExplanation: "Returns 2026-03-31 instead of NULL.",
                CompliantSql: "SELECT EOMONTH('2026-03-15', 0);",
                CompliantExplanation: "Pass an explicit integer offset or handle NULL before calling EOMONTH."),
        ]);

    public static RuleDocContent RlsBlockPredicateBypassedByInsteadOfTrigger { get; } = new(
        WhyItMatters: """
            When a table has both a Row-Level Security BLOCK PREDICATE and an enabled INSTEAD OF trigger, DML runs the
            trigger body directly and skips the BLOCK PREDICATE on the base table.
            """,
        HowToFixIt: "Enforce the block predicate inside the INSTEAD OF trigger or use an AFTER trigger instead.",
        Examples:
        [
            new RuleDocExample(
                Title: "BLOCK PREDICATE bypassed by INSTEAD OF trigger",
                NoncompliantSql: "INSERT INTO dbo.SecuredTable(Id, TenantId) VALUES (1, 999);",
                NoncompliantExplanation: "An INSTEAD OF INSERT trigger on dbo.SecuredTable bypasses the BLOCK PREDICATE.",
                CompliantSql: "EXEC dbo.InsertSecuredRow @Id = 1, @TenantId = 999;",
                CompliantExplanation: "Use an AFTER trigger or validate tenant rules explicitly inside the INSTEAD OF trigger."),
        ]);

    public static RuleDocContent RlsFilterPredicateSilentDmlNoop { get; } = new(
        WhyItMatters: """
            UPDATE, DELETE, or MERGE against a table with an enabled Row-Level Security FILTER PREDICATE silently
            skips rows excluded by the filter predicate (0 rows affected, no error).
            """,
        HowToFixIt: "Verify caller security context and predicate behavior when modifying rows under an RLS FILTER PREDICATE.",
        Examples:
        [
            new RuleDocExample(
                Title: "UPDATE on table with RLS FILTER PREDICATE",
                NoncompliantSql: "UPDATE dbo.FilteredTable SET Flag = 1 WHERE Id = 42;",
                NoncompliantExplanation: "Rows hidden by the FILTER PREDICATE are silently not updated.",
                CompliantSql: "SELECT Flag FROM dbo.FilteredTable WHERE Id = 42;",
                CompliantExplanation: "Confirm session context/UNMASK permissions before relying on DML row counts."),
        ]);

    public static RuleDocContent DdmPersistedByInsertOrSelectInto { get; } = new(
        WhyItMatters: """
            INSERT ... SELECT or SELECT ... INTO reading a Dynamic Data Masking (MASKED WITH) column persists the
            evaluated output into a destination table without preserving masking metadata.
            """,
        HowToFixIt: "Exclude masked columns from persistent copies or enforce explicit UNMASK permissions.",
        Examples:
        [
            new RuleDocExample(
                Title: "Copying a MASKED column with INSERT ... SELECT",
                NoncompliantSql: "INSERT INTO dbo.AuditCopy (Email) SELECT Email FROM dbo.Customers;",
                NoncompliantExplanation: "Copies the masked (or unmasked, for UNMASK callers) values into a non-masked column.",
                CompliantSql: "INSERT INTO dbo.AuditCopy (CustomerId) SELECT CustomerId FROM dbo.Customers;",
                CompliantExplanation: "Copy non-sensitive identifiers instead of persisting masked columns."),
        ]);

    public static RuleDocContent CollateCodePageCorruption { get; } = new(
        WhyItMatters: """
            Applying COLLATE to a non-Unicode char/varchar expression with a different Windows code page silently
            transliterates or replaces unrepresented characters with '?'.
            """,
        HowToFixIt: "Convert to NVARCHAR/NCHAR before re-collating across code pages, or use a UTF-8 collation.",
        Examples:
        [
            new RuleDocExample(
                Title: "Re-collating varchar across code pages",
                NoncompliantSql: "SELECT CAST('abc' AS VARCHAR(10)) COLLATE Polish_CI_AS;",
                NoncompliantExplanation: "Changes the non-Unicode code page from 1252 to 1250 and can corrupt characters.",
                CompliantSql: "SELECT CAST(N'abc' AS NVARCHAR(10)) COLLATE Polish_CI_AS;",
                CompliantExplanation: "Keep text in NVARCHAR/NCHAR when changing collations across code pages."),
        ]);

    public static RuleDocContent StringLiteralBackslashNewlineContinuation { get; } = new(
        WhyItMatters: """
            A backslash immediately before a newline inside a T-SQL string or hex literal is treated as a line-continuation
            marker: SQL Server silently strips both the backslash and the newline.
            """,
        HowToFixIt: "Close the string before the newline and concatenate across lines, or avoid ending a line with '\\'.",
        Examples:
        [
            new RuleDocExample(
                Title: "Backslash-newline inside string literal",
                NoncompliantSql: "SELECT 'C:\\temp\\\nfile.txt';",
                NoncompliantExplanation: "SQL Server removes '\\' and the newline, producing 'C:\\tempfile.txt'.",
                CompliantSql: "SELECT 'C:\\temp\\' + CHAR(10) + 'file.txt';",
                CompliantExplanation: "Concatenate CHAR(10)/CHAR(13) or separate string literals explicitly."),
        ]);

    public static RuleDocContent MoneyLiteralRounding { get; } = new(
        WhyItMatters: """
            MONEY literals only have 4 fractional decimal places; any literal with 5 or more fractional digits is silently
            rounded to 4 decimal places at compile time.
            """,
        HowToFixIt: "Use DECIMAL/NUMERIC with sufficient scale instead of MONEY literals when > 4 fractional digits matter.",
        Examples:
        [
            new RuleDocExample(
                Title: "Money literal with 5 fractional digits",
                NoncompliantSql: "SELECT $1.23456;",
                NoncompliantExplanation: "Silently rounds to 1.2346.",
                CompliantSql: "SELECT CAST(1.23456 AS DECIMAL(18, 5));",
                CompliantExplanation: "Use DECIMAL(18, 5) to preserve all 5 fractional digits."),
        ]);

    public static RuleDocContent LikeOnNonStringStyleZero { get; } = new(
        WhyItMatters: """
            Using LIKE on a DATETIME, SMALLDATETIME, FLOAT, REAL, or MONEY expression implicitly converts the left side
            to VARCHAR using default style 0, formatting dates as 'Mon dd yyyy hh:miAM' and large floats in scientific notation.
            """,
        HowToFixIt: "Format explicitly with CONVERT(..., style) or use native range/equality predicates.",
        Examples:
        [
            new RuleDocExample(
                Title: "LIKE on a DATETIME column",
                NoncompliantSql: "SELECT Id FROM dbo.Events WHERE CreatedAt LIKE '2026-%';",
                NoncompliantExplanation: "Style 0 formats CreatedAt as 'Mar 15 2026 12:00AM', so '2026-%' never matches.",
                CompliantSql: "SELECT Id FROM dbo.Events WHERE CreatedAt >= '20260101' AND CreatedAt < '20270101';",
                CompliantExplanation: "Use an index-friendly date range predicate."),
        ]);

    public static RuleDocContent RepeatedNextValueForSameSequence { get; } = new(
        WhyItMatters: """
            Calling NEXT VALUE FOR on the same sequence more than once in a single statement returns the exact same value
            for both calls on each row rather than incrementing twice.
            """,
        HowToFixIt: "Use one NEXT VALUE FOR expression per row or separate statements/sequences if distinct values are needed.",
        Examples:
        [
            new RuleDocExample(
                Title: "Same sequence called twice in one SELECT",
                NoncompliantSql: "SELECT NEXT VALUE FOR dbo.Seq1 AS A, NEXT VALUE FOR dbo.Seq1 AS B;",
                NoncompliantExplanation: "A and B receive the same value rather than consecutive numbers.",
                CompliantSql: "SELECT NEXT VALUE FOR dbo.Seq1 AS A, NEXT VALUE FOR dbo.Seq2 AS B;",
                CompliantExplanation: "Use distinct sequences or separate statements when distinct numbers are needed."),
        ]);

    public static RuleDocContent RaiserrorLowSeverityLeavesErrorZero { get; } = new(
        WhyItMatters: """
            RAISERROR with severity <= 10 and no WITH SETERROR leaves @@ERROR equal to 0, so a subsequent @@ERROR check
            treats the failure as success.
            """,
        HowToFixIt: "Use THROW, raise severity >= 11, or add WITH SETERROR when checking @@ERROR.",
        Examples:
        [
            new RuleDocExample(
                Title: "RAISERROR severity 10 followed by @@ERROR check",
                NoncompliantSql: "RAISERROR('Warn', 10, 1); IF @@ERROR <> 0 RETURN;",
                NoncompliantExplanation: "@@ERROR remains 0 unless WITH SETERROR or severity >= 11 is used.",
                CompliantSql: "RAISERROR('Warn', 10, 1) WITH SETERROR; IF @@ERROR <> 0 RETURN;",
                CompliantExplanation: "Add WITH SETERROR so @@ERROR reflects the raised message number."),
        ]);

    public static RuleDocContent BuiltinIntArgTruncated { get; } = new(
        WhyItMatters: """
            Passing a fractional DECIMAL, FLOAT, or REAL value to an integer-length built-in parameter (LEFT, RIGHT,
            SUBSTRING, REPLICATE, SPACE, CHAR, NCHAR, STUFF, CHARINDEX, DATEFROMPARTS, ROUND) silently truncates toward zero.
            """,
        HowToFixIt: "Cast or round the argument explicitly to INT before passing it to the built-in.",
        Examples:
        [
            new RuleDocExample(
                Title: "Fractional length passed to LEFT",
                NoncompliantSql: "SELECT LEFT('abcdef', 2.9);",
                NoncompliantExplanation: "2.9 is silently truncated to 2, returning 'ab'.",
                CompliantSql: "SELECT LEFT('abcdef', 2);",
                CompliantExplanation: "Pass an integer expression or explicit CAST."),
        ]);

    public static RuleDocContent MultipleDistinctAggregatesReread { get; } = new(
        WhyItMatters: """
            Multiple DISTINCT aggregates over different expressions in the same query block prevent single-pass hash
            aggregation and can force spools or repeated table scans.
            """,
        HowToFixIt: "Pre-aggregate in separate CTEs or rewrite using conditional aggregation where possible.",
        Examples:
        [
            new RuleDocExample(
                Title: "Two DISTINCT aggregates on different columns",
                NoncompliantSql: "SELECT COUNT(DISTINCT CustomerId), COUNT(DISTINCT ProductId) FROM dbo.Orders;",
                NoncompliantExplanation: "Forces separate spool/distinct passes over dbo.Orders.",
                CompliantSql: "SELECT (SELECT COUNT(DISTINCT CustomerId) FROM dbo.Orders), (SELECT COUNT(DISTINCT ProductId) FROM dbo.Orders);",
                CompliantExplanation: "Split independent DISTINCT aggregations when avoiding multi-spool plans."),
        ]);

    public static RuleDocContent RepeatedScalarSubqueryOrExists { get; } = new(
        WhyItMatters: """
            Repeating an identical scalar subquery or EXISTS predicate multiple times in the same query block evaluates
            the subquery repeatedly.
            """,
        HowToFixIt: "Lift the repeated subquery into a CTE, derived table, or OUTER APPLY.",
        Examples:
        [
            new RuleDocExample(
                Title: "Identical scalar subquery evaluated twice",
                NoncompliantSql: "SELECT (SELECT MAX(x) FROM dbo.T), (SELECT MAX(x) FROM dbo.T) + 1;",
                NoncompliantExplanation: "Evaluates the identical subquery twice.",
                CompliantSql: "WITH M AS (SELECT MAX(x) AS MaxX FROM dbo.T) SELECT MaxX, MaxX + 1 FROM M;",
                CompliantExplanation: "Compute the subquery once in a CTE or APPLY."),
        ]);

    public static RuleDocContent UniqueKeyUpdateWideSpool { get; } = new(
        WhyItMatters: """
            Updating a column that participates in a UNIQUE or PRIMARY KEY index with a non-constant expression can force
            a wide Eager Table Spool to prevent transient duplicate-key violations during row-by-row updates.
            """,
        HowToFixIt: "Avoid in-place non-constant updates to unique key columns when possible, or stage changes.",
        Examples:
        [
            new RuleDocExample(
                Title: "In-place increment of a PRIMARY KEY / UNIQUE column",
                NoncompliantSql: "UPDATE dbo.Items SET SortKey = SortKey + 1;",
                NoncompliantExplanation: "Requires wide Eager Table Spool protection for unique key enforcement.",
                CompliantSql: "UPDATE dbo.Items SET Payload = Payload + 1;",
                CompliantExplanation: "Keep unique keys immutable or stage key shifts outside hot updates."),
        ]);
}
