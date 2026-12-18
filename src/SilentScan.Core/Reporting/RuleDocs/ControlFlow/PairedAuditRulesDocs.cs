namespace SilentScan.Core.Reporting.RuleDocs.ControlFlow;

internal static class PairedAuditRulesDocs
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

    public static RuleDocContent ColumnsUpdatedByteOrder { get; } = new(
        WhyItMatters: """
            COLUMNS_UPDATED() is a varbinary bitmask whose first byte holds columns 1 to 8, lowest bit first. A bitwise AND
            with an integer literal reads it as a big-endian integer, so on a table with more than 8 columns a mask of 255
            or less tests the last byte of the bitmask, not columns 1 to 8.
            """,
        HowToFixIt: "Select the byte you mean with SUBSTRING(COLUMNS_UPDATED(), n, 1), or use UPDATE(column).",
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
            return NULL instead of raising an error when the key is not open or the certificate is missing. An UPDATE
            assigning the result to a nullable column then replaces the stored value with NULL.
            """,
        HowToFixIt: "Keep the old value when the function returns NULL, or assign to a NOT NULL column so a failure raises an error.",
        Examples:
        [
            new RuleDocExample(
                Title: "UPDATE with ENCRYPTBYKEY into a nullable column",
                NoncompliantSql: "UPDATE dbo.Cards SET CardNumberEnc = ENCRYPTBYKEY(KEY_GUID('CardKey'), CardNumber);",
                NoncompliantExplanation: "If CardKey is not open, CardNumberEnc becomes NULL for every row and no error is raised.",
                CompliantSql: "UPDATE dbo.Cards SET CardNumberEnc = ISNULL(ENCRYPTBYKEY(KEY_GUID('CardKey'), CardNumber), CardNumberEnc);",
                CompliantExplanation: "A failed encryption keeps the stored value."),
        ]);
}
