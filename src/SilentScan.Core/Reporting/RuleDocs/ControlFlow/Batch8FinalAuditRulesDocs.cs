namespace SilentScan.Core.Reporting.RuleDocs.ControlFlow;

internal static class Batch8FinalAuditRulesDocs
{
    public static RuleDocContent DecompressEmptyBinaryNoError { get; } = new(
        WhyItMatters: """
            DECOMPRESS(0x) bypasses GZipStream validation and silently returns 0x (0 bytes) with success status instead of
            raising Msg 9826 or returning NULL.
            """,
        HowToFixIt: "Check DATALENGTH(expr) > 0 before calling DECOMPRESS.",
        Examples:
        [
            new RuleDocExample(
                Title: "DECOMPRESS on empty binary literal",
                NoncompliantSql: "SELECT DECOMPRESS(0x);",
                NoncompliantExplanation: "Returns 0x instead of failing on an invalid empty gzip payload.",
                CompliantSql: "SELECT CASE WHEN DATALENGTH(@b) > 0 THEN DECOMPRESS(@b) END;",
                CompliantExplanation: "Guard empty binary payloads explicitly before decompression."),
        ]);

    public static RuleDocContent SetBitBinaryCoercesInvalidBit { get; } = new(
        WhyItMatters: """
            SET_BIT on a binary or varbinary value does not validate that bit_value is 0 or 1: it checks only the low
            byte, so 2 sets the bit and 256 silently clears it.
            """,
        HowToFixIt: "Pass only 0 or 1 as the third argument to SET_BIT.",
        Examples:
        [
            new RuleDocExample(
                Title: "SET_BIT on varbinary with bit_value 256",
                NoncompliantSql: "SELECT SET_BIT(0x01, 0, 256);",
                NoncompliantExplanation: "Low byte of 256 is 0, so SQL Server clears bit 0 and returns 0x00.",
                CompliantSql: "SELECT SET_BIT(0x01, 0, 0);",
                CompliantExplanation: "Use explicit 0 or 1 bit values."),
        ]);

    public static RuleDocContent RoundNullFunctionIgnored { get; } = new(
        WhyItMatters: """
            ROUND(x, length, NULL) treats a NULL third argument as 0 (rounding) in scalar mode instead of returning NULL,
            and in Batch Mode can leak the previous row's function flag across rows.
            """,
        HowToFixIt: "Pass an explicit 0 or 1, or guard against NULL before calling ROUND.",
        Examples:
        [
            new RuleDocExample(
                Title: "ROUND with NULL third argument",
                NoncompliantSql: "SELECT ROUND(1.56, 1, NULL);",
                NoncompliantExplanation: "Returns 1.60 instead of NULL.",
                CompliantSql: "SELECT ROUND(1.56, 1, 0);",
                CompliantExplanation: "Pass an explicit non-null operation flag."),
        ]);

    public static RuleDocContent RegexpInstrNullReturnOptionIgnored { get; } = new(
        WhyItMatters: """
            REGEXP_INSTR omits the NULL check on its 5th argument (return_option), returning a match position or failing
            when stale slot memory exceeds 1 instead of returning NULL.
            """,
        HowToFixIt: "Pass an explicit 0 or 1 return_option, or guard against NULL before calling REGEXP_INSTR.",
        Examples:
        [
            new RuleDocExample(
                Title: "REGEXP_INSTR with NULL return_option",
                NoncompliantSql: "SELECT REGEXP_INSTR('abc', 'b', 1, 1, NULL);",
                NoncompliantExplanation: "Returns 2 instead of NULL.",
                CompliantSql: "SELECT REGEXP_INSTR('abc', 'b', 1, 1, 0);",
                CompliantExplanation: "Pass an explicit 0 or 1 return_option."),
        ]);

    public static RuleDocContent Base64EncodeNullUrlSafeIgnored { get; } = new(
        WhyItMatters: """
            BASE64_ENCODE(expr, NULL) treats a NULL url_safe argument as 0 (standard Base64 with +/ and =) instead of
            returning NULL.
            """,
        HowToFixIt: "Pass an explicit 0 or 1 bit flag or guard against NULL before calling BASE64_ENCODE.",
        Examples:
        [
            new RuleDocExample(
                Title: "BASE64_ENCODE with NULL url_safe",
                NoncompliantSql: "SELECT BASE64_ENCODE(0x414243, NULL);",
                NoncompliantExplanation: "Returns 'QUJD' instead of NULL.",
                CompliantSql: "SELECT BASE64_ENCODE(0x414243, 0);",
                CompliantExplanation: "Pass an explicit 0 or 1 url_safe flag."),
        ]);

    public static RuleDocContent MoneyOrDecimalAnglePrecisionLoss { get; } = new(
        WhyItMatters: """
            RADIANS and DEGREES on MONEY/SMALLMONEY return 4-decimal MONEY (zeroing small inputs), and on high-precision
            DECIMAL convert through 53-bit IEEE-754 double before scaling back, losing low digits past 15 significant digits.
            """,
        HowToFixIt: "Cast the input to FLOAT explicitly when trigonometric precision is needed.",
        Examples:
        [
            new RuleDocExample(
                Title: "RADIANS on SMALLMONEY",
                NoncompliantSql: "SELECT RADIANS(CAST(0.001 AS SMALLMONEY));",
                NoncompliantExplanation: "Rounds silently to 0.0000.",
                CompliantSql: "SELECT RADIANS(CAST(0.001 AS FLOAT));",
                CompliantExplanation: "Convert to FLOAT before calling RADIANS or DEGREES."),
        ]);

    public static RuleDocContent ChangeCaseUtf8ExpansionTruncatesToEmpty { get; } = new(
        WhyItMatters: """
            LOWER and UPPER on non-MAX UTF-8 or DBCS varchar(N) columns silently return '' (empty string) if case folding
            expands the encoded byte length past the 8000-byte non-LOB limit.
            """,
        HowToFixIt: "Cast to VARCHAR(MAX) or NVARCHAR(MAX) before calling LOWER/UPPER on large UTF-8 strings.",
        Examples:
        [
            new RuleDocExample(
                Title: "LOWER on UTF-8 varchar(8000) column",
                NoncompliantSql: "SELECT LOWER(Utf8Text) FROM dbo.Docs;",
                NoncompliantExplanation: "Returns '' silently if case folding expands UTF-8 bytes past 8000.",
                CompliantSql: "SELECT LOWER(CAST(Utf8Text AS VARCHAR(MAX))) FROM dbo.Docs;",
                CompliantExplanation: "Use VARCHAR(MAX) to avoid the 8000-byte buffer failure."),
        ]);

    public static RuleDocContent StuffNullReplacementDeletesChars { get; } = new(
        WhyItMatters: """
            STUFF(expr, start, length, NULL) treats a NULL replacement string as empty ('') and deletes length characters
            instead of returning NULL.
            """,
        HowToFixIt: "Pass '' explicitly if deletion is intended, or guard against NULL before calling STUFF.",
        Examples:
        [
            new RuleDocExample(
                Title: "STUFF with NULL replacement",
                NoncompliantSql: "SELECT STUFF('abcdef', 2, 3, NULL);",
                NoncompliantExplanation: "Returns 'aef' instead of NULL.",
                CompliantSql: "SELECT STUFF('abcdef', 2, 3, '');",
                CompliantExplanation: "Use '' explicitly when deleting a substring."),
        ]);

    public static RuleDocContent XmlSchemaFacetWarning { get; } = new(
        WhyItMatters: """
            CREATE/ALTER XML SCHEMA COLLECTION with pattern facets on numeric/date/boolean types or enumeration/min/max
            facets on xs:float/xs:double emits severity-10 warning 6966 because round-tripping is not guaranteed.
            """,
        HowToFixIt: "Avoid pattern facets on non-string XSD types and range/enumeration facets on xs:float/xs:double.",
        Examples:
        [
            new RuleDocExample(
                Title: "Pattern facet on xs:integer in XML SCHEMA COLLECTION",
                NoncompliantSql: "CREATE XML SCHEMA COLLECTION dbo.S AS N'<xs:schema xmlns:xs=\"http://www.w3.org/2001/XMLSchema\"><xs:simpleType name=\"T\"><xs:restriction base=\"xs:integer\"><xs:pattern value=\"[0-9]+\"/></xs:restriction></xs:simpleType></xs:schema>';",
                NoncompliantExplanation: "Emits warning 6966 because pattern facets on numeric types can impede round-tripping.",
                CompliantSql: "CREATE XML SCHEMA COLLECTION dbo.S AS N'<xs:schema xmlns:xs=\"http://www.w3.org/2001/XMLSchema\"><xs:simpleType name=\"T\"><xs:restriction base=\"xs:integer\"><xs:minInclusive value=\"0\"/></xs:restriction></xs:simpleType></xs:schema>';",
                CompliantExplanation: "Use numeric range facets on integer types instead of pattern facets."),
        ]);

    public static RuleDocContent VectorZeroNormSilentResult { get; } = new(
        WhyItMatters: """
            VECTOR_NORMALIZE on a zero-norm vector returns the zero vector unchanged instead of NULL/error, and
            VECTOR_DISTANCE('cosine', ...) returns distance 1.0 even between identical zero vectors.
            """,
        HowToFixIt: "Filter or guard zero vectors before calling VECTOR_NORMALIZE or cosine VECTOR_DISTANCE.",
        Examples:
        [
            new RuleDocExample(
                Title: "VECTOR_DISTANCE cosine on zero vector",
                NoncompliantSql: "SELECT VECTOR_DISTANCE('cosine', CAST('[0,0,0]' AS VECTOR(3)), CAST('[0,0,0]' AS VECTOR(3)));",
                NoncompliantExplanation: "Returns 1.0 instead of 0.0 or NULL.",
                CompliantSql: "SELECT VECTOR_DISTANCE('euclidean', CAST('[0,0,0]' AS VECTOR(3)), CAST('[0,0,0]' AS VECTOR(3)));",
                CompliantExplanation: "Ensure vectors are non-zero for cosine distance."),
        ]);

    public static RuleDocContent ConvertXmlStripsDoctypeDtd { get; } = new(
        WhyItMatters: """
            CONVERT(XML, literal, 2|3) or TRY_CONVERT(XML, literal, 2|3) with a DOCTYPE declaration emits warning 6338,
            silently strips the DOCTYPE node, and ignores external DTD subsets.
            """,
        HowToFixIt: "Remove DOCTYPE declarations or parse XML without relying on external DTD subsets.",
        Examples:
        [
            new RuleDocExample(
                Title: "CONVERT XML style 2 with DOCTYPE",
                NoncompliantSql: "SELECT CONVERT(XML, '<!DOCTYPE r SYSTEM \"ext.dtd\"><r/>', 2);",
                NoncompliantExplanation: "Strips the DOCTYPE and ignores ext.dtd with warning 6338.",
                CompliantSql: "SELECT CONVERT(XML, '<r/>', 1);",
                CompliantExplanation: "Use style 0/1 with DTD-free XML fragments."),
        ]);

    public static RuleDocContent DdmBypassedByIndexedViewNoExpand { get; } = new(
        WhyItMatters: """
            Querying a schema-bound indexed view with WITH (NOEXPAND) binds directly to the view's index and completely
            bypasses Dynamic Data Masking (MASKED WITH) defined on the underlying base table columns.
            """,
        HowToFixIt: "Restrict SELECT permissions on the indexed view or enforce masking outside the view.",
        Examples:
        [
            new RuleDocExample(
                Title: "SELECT from indexed view WITH (NOEXPAND) over masked column",
                NoncompliantSql: "SELECT Email FROM dbo.V_Customers WITH (NOEXPAND);",
                NoncompliantExplanation: "Returns unmasked base-table Email values even for users without UNMASK.",
                CompliantSql: "SELECT Email FROM dbo.V_Customers;",
                CompliantExplanation: "Do not expose masked columns through NOEXPAND views to unprivileged callers."),
        ]);

    public static RuleDocContent BinaryChecksumDropsNonComparableOrNull { get; } = new(
        WhyItMatters: """
            BINARY_CHECKSUM silently ignores non-comparable arguments (TEXT, NTEXT, IMAGE, XML, JSON, VECTOR, GEOMETRY,
            GEOGRAPHY, Always Encrypted randomized) and untyped NULL literals instead of failing or hashing them.
            """,
        HowToFixIt: "Exclude non-comparable columns or use HASHBYTES/CHECKSUM on explicitly converted values.",
        Examples:
        [
            new RuleDocExample(
                Title: "BINARY_CHECKSUM with XML or untyped NULL",
                NoncompliantSql: "SELECT BINARY_CHECKSUM(Id, NULL) FROM dbo.T;",
                NoncompliantExplanation: "NULL is silently dropped, so BINARY_CHECKSUM(Id, NULL) equals BINARY_CHECKSUM(Id).",
                CompliantSql: "SELECT BINARY_CHECKSUM(Id) FROM dbo.T;",
                CompliantExplanation: "Pass only comparable, non-NULL-literal expressions."),
        ]);

    public static RuleDocContent CursorDowngradedByOptionsOrTrigger { get; } = new(
        WhyItMatters: """
            A KEYSET or DYNAMIC cursor over a computed-column index with non-conforming SET options or over trigger
            inserted/deleted tables silently downgrades to a SnapShot (Read Only) tempdb worktable cursor.
            """,
        HowToFixIt: "Use conforming SET options or declare a STATIC / LOCAL FAST_FORWARD cursor explicitly.",
        Examples:
        [
            new RuleDocExample(
                Title: "DYNAMIC cursor over inserted in a trigger",
                NoncompliantSql: "DECLARE c CURSOR DYNAMIC FOR SELECT Id FROM inserted;",
                NoncompliantExplanation: "Downgrades silently to SnapShot Read Only populated into tempdb.",
                CompliantSql: "DECLARE c CURSOR LOCAL STATIC FOR SELECT Id FROM inserted;",
                CompliantExplanation: "Use set-based trigger logic or declare STATIC explicitly."),
        ]);

    public static RuleDocContent FastForwardCursorTempdbWorktable { get; } = new(
        WhyItMatters: """
            A FAST_FORWARD cursor with an ORDER BY that is not satisfied by an index key silently materializes all rows
            into a tempdb worktable (PopulateQuery) on OPEN instead of streaming.
            """,
        HowToFixIt: "Create a supporting index for the ORDER BY or replace the cursor with a set-based query.",
        Examples:
        [
            new RuleDocExample(
                Title: "FAST_FORWARD cursor with unindexed ORDER BY",
                NoncompliantSql: "DECLARE c CURSOR FAST_FORWARD FOR SELECT Id, Name FROM dbo.T ORDER BY Name;",
                NoncompliantExplanation: "Materializes dbo.T into a tempdb worktable if Name does not lead an index.",
                CompliantSql: "SELECT Id, Name FROM dbo.T ORDER BY Name;",
                CompliantExplanation: "Use a set-based query or add an index leading on Name."),
        ]);
}
