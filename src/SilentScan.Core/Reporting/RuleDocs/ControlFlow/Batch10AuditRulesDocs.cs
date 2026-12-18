namespace SilentScan.Core.Reporting.RuleDocs.ControlFlow;

internal static class Batch10AuditRulesDocs
{
    public static RuleDocContent ProcOutputKeywordOmitted { get; } = new(
        WhyItMatters: """
            Passing a variable to an OUTPUT parameter without the OUTPUT keyword at the call site is accepted. The
            procedure runs and sets its parameter, but nothing is copied back, so the caller's variable keeps its old value.
            """,
        HowToFixIt: "Add OUTPUT after the variable in the EXEC argument list.",
        Examples:
        [
            new RuleDocExample(
                Title: "OUTPUT parameter called without OUTPUT",
                NoncompliantSql: "DECLARE @v INT = 1; EXEC dbo.GetCount @n = @v;",
                NoncompliantExplanation: "@v is still 1 after the call even though dbo.GetCount assigned its OUTPUT parameter.",
                CompliantSql: "DECLARE @v INT = 1; EXEC dbo.GetCount @n = @v OUTPUT;",
                CompliantExplanation: "OUTPUT at the call site copies the value back into @v."),
        ]);

    public static RuleDocContent ColumnsUpdatedIntegerConversion { get; } = new(
        WhyItMatters: """
            COLUMNS_UPDATED() is a varbinary bitmask whose first byte holds columns 1 to 8, lowest bit first. Used with a
            bitwise operator, an integer comparison or an integer cast, it is read as a big-endian integer, so on a table
            with more than 8 columns the tested bits belong to other columns and bytes beyond the integer width are dropped.
            """,
        HowToFixIt: "Test one byte at a time with SUBSTRING(COLUMNS_UPDATED(), n, 1) & mask, or use UPDATE(column).",
        Examples:
        [
            new RuleDocExample(
                Title: "Bit test of COLUMNS_UPDATED on a wide table",
                NoncompliantSql: "CREATE TRIGGER dbo.tr ON dbo.Wide AFTER UPDATE AS IF (COLUMNS_UPDATED() & 1) > 0 SELECT 1;",
                NoncompliantExplanation: "With 10 columns the integer value of the mask is byte 1 * 256 + byte 2, so & 1 never sees column 1.",
                CompliantSql: "CREATE TRIGGER dbo.tr ON dbo.Wide AFTER UPDATE AS IF UPDATE(Col1) SELECT 1;",
                CompliantExplanation: "UPDATE(column) binds to the column itself."),
        ]);

    public static RuleDocContent CryptoFunctionNullOverwritesColumn { get; } = new(
        WhyItMatters: """
            ENCRYPTBYKEY, ENCRYPTBYCERT, ENCRYPTBYASYMKEY, the matching DECRYPTBY functions, SIGNBYCERT and SIGNBYASYMKEY
            return NULL instead of raising an error when the key is not open, the certificate is missing or the value does not
            fit. An UPDATE assigning the result to a nullable column then replaces the stored value with NULL.
            """,
        HowToFixIt: "Check the result for NULL before assigning it, or assign it to a NOT NULL column so a failure raises an error.",
        Examples:
        [
            new RuleDocExample(
                Title: "UPDATE with ENCRYPTBYKEY into a nullable column",
                NoncompliantSql: "UPDATE dbo.Cards SET CardNumberEnc = ENCRYPTBYKEY(KEY_GUID('CardKey'), CardNumber);",
                NoncompliantExplanation: "If CardKey is not open, CardNumberEnc becomes NULL for every row and no error is raised.",
                CompliantSql: "UPDATE dbo.Cards SET CardNumberEnc = ENCRYPTBYKEY(KEY_GUID('CardKey'), CardNumber) WHERE ENCRYPTBYKEY(KEY_GUID('CardKey'), CardNumber) IS NOT NULL;",
                CompliantExplanation: "Rows are only updated when encryption succeeded."),
        ]);

    public static RuleDocContent PermissionAllIsNotEveryPermission { get; } = new(
        WhyItMatters: """
            GRANT, DENY and REVOKE ALL cover a fixed subset of permissions. ALTER, CONTROL, VIEW DEFINITION and TAKE OWNERSHIP
            are left out, and the engine only prints a severity-10 warning.
            """,
        HowToFixIt: "Name the permissions explicitly.",
        Examples:
        [
            new RuleDocExample(
                Title: "GRANT ALL",
                NoncompliantSql: "GRANT ALL ON OBJECT::dbo.Orders TO Reporter;",
                NoncompliantExplanation: "Reporter does not receive ALTER or CONTROL, and a later REVOKE ALL does not remove them either.",
                CompliantSql: "GRANT SELECT, INSERT, UPDATE, DELETE ON OBJECT::dbo.Orders TO Reporter;",
                CompliantExplanation: "Each permission is stated."),
        ]);

    public static RuleDocContent SequenceCacheOneBecomesNoCache { get; } = new(
        WhyItMatters: """
            CREATE or ALTER SEQUENCE with CACHE 1 is silently turned into NO CACHE, so every NEXT VALUE FOR writes the
            sequence state to disk.
            """,
        HowToFixIt: "Use a larger cache size, such as CACHE 50, or state NO CACHE on purpose.",
        Examples:
        [
            new RuleDocExample(
                Title: "Sequence with CACHE 1",
                NoncompliantSql: "CREATE SEQUENCE dbo.OrderNumber AS INT CACHE 1;",
                NoncompliantExplanation: "The engine prints 'set to NO CACHE' and logs every value.",
                CompliantSql: "CREATE SEQUENCE dbo.OrderNumber AS INT CACHE 50;",
                CompliantExplanation: "Values are handed out from memory."),
        ]);
}
