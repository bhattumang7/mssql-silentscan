namespace SilentScan.Core.Reporting.RuleDocs.ControlFlow;

internal static class PairedBuiltinRulesDocs
{
    public static RuleDocContent EomonthNullMonthAsZero { get; } = new(
        WhyItMatters: "EOMONTH(start_date, NULL) does not return NULL. SQL Server treats the NULL month offset as 0 and returns the end of start_date's own month.",
        HowToFixIt: "Return NULL explicitly, or pass a non-NULL month offset.",
        Examples:
        [
            new RuleDocExample(
                Title: "EomonthNullMonthAsZero",
                NoncompliantSql: "SELECT EOMONTH('2024-03-15', NULL);",
                NoncompliantExplanation: "Returns 2024-03-31 instead of NULL.",
                CompliantSql: "SELECT EOMONTH('2024-03-15', 0);",
                CompliantExplanation: "State the offset you mean."),
        ]);

    public static RuleDocContent SetBitInvalidValue { get; } = new(
        WhyItMatters: """
            SET_BIT on a binary value does not reject a bit value other than 0 or 1. Only the low byte is
            used, so 2 sets the bit and 256 clears it.
            """,
        HowToFixIt: """
            Pass 0 or 1 as the bit value.
            """,
        Examples:
        [
            new RuleDocExample(
                Title: "A bit value outside 0 and 1",
                NoncompliantSql: """
                    SELECT SET_BIT(0x00, 0, 256);
                    """,
                NoncompliantExplanation: "The bit is cleared although the value is not 0.",
                CompliantSql: """
                    SELECT SET_BIT(0x00, 0, 1);
                    """,
                CompliantExplanation: "The intent is explicit."),
        ]);

    public static RuleDocContent DecompressEmptyBinaryNoError { get; } = new(
        WhyItMatters: "DECOMPRESS(0x) skips the gzip check and returns an empty value, while any other invalid payload raises an error.",
        HowToFixIt: "Guard the call so that an empty payload gives NULL.",
        Examples:
        [
            new RuleDocExample(
                Title: "DecompressEmptyBinaryNoError",
                NoncompliantSql: "SELECT DECOMPRESS(0x);",
                NoncompliantExplanation: "Returns an empty value instead of an error or NULL.",
                CompliantSql: "SELECT CAST(NULL AS VARBINARY(MAX));",
                CompliantExplanation: "Say NULL when there is nothing to decompress."),
        ]);

    public static RuleDocContent StuffNullReplacementDeletesChars { get; } = new(
        WhyItMatters: "STUFF with a NULL replacement does not return NULL. It deletes length characters, as if the replacement were an empty string.",
        HowToFixIt: "Return NULL explicitly, or pass '' when deleting is what you want.",
        Examples:
        [
            new RuleDocExample(
                Title: "StuffNullReplacementDeletesChars",
                NoncompliantSql: "SELECT STUFF('abcdef', 2, 3, NULL);",
                NoncompliantExplanation: "Returns 'aef' instead of NULL.",
                CompliantSql: "SELECT STUFF('abcdef', 2, 3, '');",
                CompliantExplanation: "Deleting is stated."),
        ]);

    public static RuleDocContent RoundNullFunctionIgnored { get; } = new(
        WhyItMatters: "ROUND with a NULL third argument does not return NULL. It rounds as if 0 had been passed.",
        HowToFixIt: "Return NULL explicitly, or pass 0 or 1 for the third argument.",
        Examples:
        [
            new RuleDocExample(
                Title: "RoundNullFunctionIgnored",
                NoncompliantSql: "SELECT ROUND(1.56, 1, NULL);",
                NoncompliantExplanation: "Returns 1.60 instead of NULL.",
                CompliantSql: "SELECT ROUND(1.56, 1, 0);",
                CompliantExplanation: "The operation is stated."),
        ]);

    public static RuleDocContent MoneyLiteralRounding { get; } = new(
        WhyItMatters: "A MONEY literal such as $1.23456 is typed as money, which keeps four decimal places, so the fifth digit is rounded away.",
        HowToFixIt: "Write the number without the currency sign, or cast it to DECIMAL with enough places.",
        Examples:
        [
            new RuleDocExample(
                Title: "MoneyLiteralRounding",
                NoncompliantSql: "SELECT $1.23456;",
                NoncompliantExplanation: "Returns 1.2346.",
                CompliantSql: "SELECT CAST(1.23456 AS DECIMAL(18, 5));",
                CompliantExplanation: "All five places are kept."),
        ]);

    public static RuleDocContent RaiserrorLowSeverityLeavesErrorZero { get; } = new(
        WhyItMatters: "RAISERROR with severity 10 or lower is informational and does not set @@ERROR, unless WITH SETERROR is given. A later @@ERROR check therefore never sees it.",
        HowToFixIt: "Add WITH SETERROR, or use THROW or a severity of 11 or higher.",
        Examples:
        [
            new RuleDocExample(
                Title: "RaiserrorLowSeverityLeavesErrorZero",
                NoncompliantSql: "RAISERROR('warn', 10, 1); IF @@ERROR <> 0 RETURN;",
                NoncompliantExplanation: "@@ERROR is 0 after the RAISERROR.",
                CompliantSql: "RAISERROR('warn', 10, 1) WITH SETERROR; IF @@ERROR <> 0 RETURN;",
                CompliantExplanation: "@@ERROR carries the message number."),
        ]);

    public static RuleDocContent DateTimeFromPartsMsRounding { get; } = new(
        WhyItMatters: "DATETIME stores time in 1/300-second ticks, so DATETIMEFROMPARTS rounds a millisecond value such as 5 to the nearest tick and can roll 23:59:59.999 over to the next day.",
        HowToFixIt: "Use DATETIME2FROMPARTS with precision 3 to keep the exact milliseconds.",
        Examples:
        [
            new RuleDocExample(
                Title: "DateTimeFromPartsMsRounding",
                NoncompliantSql: "SELECT DATETIMEFROMPARTS(2024, 1, 1, 10, 0, 0, 5);",
                NoncompliantExplanation: "The 5 milliseconds are rounded to a DATETIME tick.",
                CompliantSql: "SELECT DATETIME2FROMPARTS(2024, 1, 1, 10, 0, 0, 5, 3);",
                CompliantExplanation: "All three digits of the milliseconds are kept."),
        ]);

    public static RuleDocContent ReverseSplitsSurrogates { get; } = new(
        WhyItMatters: "Without an _SC collation, REVERSE() reverses UTF-16 code units one by one, putting the low surrogate before the high surrogate and corrupting supplementary characters.",
        HowToFixIt: "Apply a supplementary-character (_SC) collation before calling REVERSE().",
        Examples:
        [
            new RuleDocExample(
                Title: "ReverseSplitsSurrogates",
                NoncompliantSql: "SELECT REVERSE(N'😀');",
                NoncompliantExplanation: "Splits the surrogate pair into two invalid UTF-16 code units.",
                CompliantSql: "SELECT REVERSE(N'😀' COLLATE Latin1_General_100_CI_AS_SC);",
                CompliantExplanation: "Keeps the surrogate pair intact."),
        ]);

    public static RuleDocContent ForXmlMissingType { get; } = new(
        WhyItMatters: "Without TYPE, FOR XML returns NVARCHAR(MAX). When nested inside another FOR XML query, SQL Server entity-encodes the inner tags as &lt; and &gt;.",
        HowToFixIt: "Add , TYPE to the inner FOR XML clause.",
        Examples:
        [
            new RuleDocExample(
                Title: "ForXmlMissingType",
                NoncompliantSql: "SELECT (SELECT 1 AS a FOR XML PATH('b')) FOR XML PATH('r');",
                NoncompliantExplanation: "Entity-encodes the inner <b> element.",
                CompliantSql: "SELECT (SELECT 1 AS a FOR XML PATH('b'), TYPE) FOR XML PATH('r');",
                CompliantExplanation: "Embeds the inner <b> element as XML."),
        ]);

    public static RuleDocContent TryParseTimeOnlyDefaultsToday { get; } = new(
        WhyItMatters: "PARSE() and TRY_PARSE() omit DateTimeStyles.NoCurrentDateDefault, so a time-only string such as '12:30' picks up today's server date rather than 1900-01-01.",
        HowToFixIt: "Use CAST() or TRY_CAST() when parsing time-only strings without a date part.",
        Examples:
        [
            new RuleDocExample(
                Title: "TryParseTimeOnlyDefaultsToday",
                NoncompliantSql: "SELECT TRY_PARSE('12:30' AS DATETIME);",
                NoncompliantExplanation: "Returns today's date at 12:30 instead of 1900-01-01 12:30.",
                CompliantSql: "SELECT TRY_CAST('12:30' AS DATETIME);",
                CompliantExplanation: "Uses 1900-01-01 as the base date."),
        ]);

    public static RuleDocContent TryParseFloatRejectsThousands { get; } = new(
        WhyItMatters: "TRY_PARSE() to FLOAT or REAL uses NumberStyles.Float without AllowThousands, so '1,000' silently evaluates to NULL.",
        HowToFixIt: "Parse via DECIMAL(38, 10) or remove the thousands separators.",
        Examples:
        [
            new RuleDocExample(
                Title: "TryParseFloatRejectsThousands",
                NoncompliantSql: "SELECT TRY_PARSE('1,000' AS FLOAT);",
                NoncompliantExplanation: "Silently returns NULL.",
                CompliantSql: "SELECT CAST(TRY_PARSE('1,000' AS DECIMAL(38, 10)) AS FLOAT);",
                CompliantExplanation: "Parses 1000.0."),
        ]);

    public static RuleDocContent TryParseIntAcceptsZeroFraction { get; } = new(
        WhyItMatters: "TRY_PARSE() to an integer type uses NumberStyles.Number, which allows '.0', whereas TRY_CAST() and TRY_CONVERT() return NULL.",
        HowToFixIt: "Use TRY_CAST() when strict integer syntax is intended.",
        Examples:
        [
            new RuleDocExample(
                Title: "TryParseIntAcceptsZeroFraction",
                NoncompliantSql: "SELECT TRY_PARSE('1.0' AS INT);",
                NoncompliantExplanation: "Returns 1 even though the input contains a decimal point.",
                CompliantSql: "SELECT TRY_CAST('1.0' AS INT);",
                CompliantExplanation: "Rejects the decimal syntax consistently with CAST/CONVERT."),
        ]);

    public static RuleDocContent TextvalidNullReturnsZero { get; } = new(
        WhyItMatters: "TEXTVALID(table_column, text_ptr) does not propagate NULL. Passing NULL as either argument returns 0 instead of NULL, so IS NULL and ISNULL() checks take the wrong branch.",
        HowToFixIt: "Return CAST(NULL AS INT) when an argument is NULL.",
        Examples:
        [
            new RuleDocExample(
                Title: "TextvalidNullReturnsZero",
                NoncompliantSql: "SELECT TEXTVALID('dbo.T.c', NULL);",
                NoncompliantExplanation: "Returns 0 instead of NULL.",
                CompliantSql: "SELECT CAST(NULL AS INT);",
                CompliantExplanation: "Preserves NULL semantics."),
        ]);

    public static RuleDocContent VerifySignedNullReturnsZero { get; } = new(
        WhyItMatters: "VERIFYSIGNEDBYCERT and VERIFYSIGNEDBYASYMKEY only propagate NULL from their first argument. A NULL clear_text or signature silently returns 0.",
        HowToFixIt: "Return CAST(NULL AS INT) when clear_text or signature is NULL.",
        Examples:
        [
            new RuleDocExample(
                Title: "VerifySignedNullReturnsZero",
                NoncompliantSql: "SELECT VERIFYSIGNEDBYCERT(1, CAST(NULL AS VARBINARY(MAX)), 0x01);",
                NoncompliantExplanation: "Returns 0 instead of NULL.",
                CompliantSql: "SELECT CAST(NULL AS INT);",
                CompliantExplanation: "Preserves NULL semantics."),
        ]);

    public static RuleDocContent ChangeTrackingMaskNullArgs { get; } = new(
        WhyItMatters: "CHANGE_TRACKING_IS_COLUMN_IN_MASK returns 0 when column_id is NULL and 1 when change_columns is NULL, violating NULL propagation.",
        HowToFixIt: "Guard NULL inputs and return CAST(NULL AS INT).",
        Examples:
        [
            new RuleDocExample(
                Title: "ChangeTrackingMaskNullArgs",
                NoncompliantSql: "SELECT CHANGE_TRACKING_IS_COLUMN_IN_MASK(CAST(NULL AS INT), 0x0000000001000000);",
                NoncompliantExplanation: "Returns 0 instead of NULL.",
                CompliantSql: "SELECT CAST(NULL AS INT);",
                CompliantExplanation: "Preserves NULL semantics."),
        ]);

    public static RuleDocContent QuotenameInvalidQuoteReturnsNull { get; } = new(
        WhyItMatters: "QUOTENAME only accepts a small set of delimiter characters. Any other character silently returns NULL, and CHAR(0)/NCHAR(0) skips quoting altogether.",
        HowToFixIt: "Use a supported delimiter or omit the second argument to default to brackets.",
        Examples:
        [
            new RuleDocExample(
                Title: "QuotenameInvalidQuoteReturnsNull",
                NoncompliantSql: "SELECT QUOTENAME('a', '-');",
                NoncompliantExplanation: "Silently returns NULL.",
                CompliantSql: "SELECT QUOTENAME('a');",
                CompliantExplanation: "Quotes the identifier with brackets."),
        ]);

    public static RuleDocContent StrOutOfRangeReturnsNull { get; } = new(
        WhyItMatters: "STR(x, length, decimal) does not raise an error when length is outside 1..8000 or decimal is negative; it silently returns NULL.",
        HowToFixIt: "Use a valid length (1..8000) and non-negative decimal count.",
        Examples:
        [
            new RuleDocExample(
                Title: "StrOutOfRangeReturnsNull",
                NoncompliantSql: "SELECT STR(1.5, 0);",
                NoncompliantExplanation: "Silently returns NULL.",
                CompliantSql: "SELECT CAST(1.5 AS VARCHAR(8000));",
                CompliantExplanation: "Formats the number instead of returning NULL."),
        ]);

    public static RuleDocContent Base64EncodeNullUrlSafe { get; } = new(
        WhyItMatters: "BASE64_ENCODE(expression, NULL) treats a NULL url_safe flag as 0 and returns standard Base64 instead of propagating NULL.",
        HowToFixIt: "Guard NULL url_safe arguments with CASE WHEN arg IS NULL THEN NULL ELSE BASE64_ENCODE(...) END.",
        Examples:
        [
            new RuleDocExample(
                Title: "Base64EncodeNullUrlSafe",
                NoncompliantSql: "SELECT BASE64_ENCODE(CAST('a' AS VARBINARY(10)), NULL);",
                NoncompliantExplanation: "Returns standard Base64 instead of NULL.",
                CompliantSql: "SELECT CASE WHEN NULL IS NULL THEN CAST(NULL AS VARCHAR(MAX)) ELSE BASE64_ENCODE(CAST('a' AS VARBINARY(10)), NULL) END;",
                CompliantExplanation: "Preserves NULL semantics."),
        ]);

    public static RuleDocContent RegexpInstrNullOption { get; } = new(
        WhyItMatters: "REGEXP_INSTR(..., NULL) treats a NULL return_option argument as 0 and returns the start position instead of propagating NULL.",
        HowToFixIt: "Guard NULL return_option arguments with CASE WHEN arg IS NULL THEN NULL ELSE REGEXP_INSTR(...) END.",
        Examples:
        [
            new RuleDocExample(
                Title: "RegexpInstrNullOption",
                NoncompliantSql: "SELECT REGEXP_INSTR('abc', 'b', 1, 1, NULL);",
                NoncompliantExplanation: "Returns 2 instead of NULL.",
                CompliantSql: "SELECT CASE WHEN NULL IS NULL THEN CAST(NULL AS INT) ELSE REGEXP_INSTR('abc', 'b', 1, 1, NULL) END;",
                CompliantExplanation: "Preserves NULL semantics."),
        ]);

    public static RuleDocContent DateBucketFractionalWidth { get; } = new(
        WhyItMatters: "DATE_BUCKET silently truncates a fractional bucket width toward zero, shifting bucket boundaries without raising an error.",
        HowToFixIt: "Pass an integer bucket width or explicitly ROUND/CAST it.",
        Examples:
        [
            new RuleDocExample(
                Title: "DateBucketFractionalWidth",
                NoncompliantSql: "SELECT DATE_BUCKET(day, 1.9, CAST('2025-01-06' AS DATE));",
                NoncompliantExplanation: "Truncates 1.9 to 1 and returns 2025-01-06.",
                CompliantSql: "SELECT DATE_BUCKET(day, CAST(ROUND(CAST(1.9 AS DECIMAL(38, 10)), 0) AS INT), CAST('2025-01-06' AS DATE));",
                CompliantExplanation: "Rounds the width explicitly."),
        ]);

    public static RuleDocContent RoundFractionalFunction { get; } = new(
        WhyItMatters: "ROUND(expression, length, function) silently truncates a fractional third argument toward zero, so values like 0.9 round instead of truncating.",
        HowToFixIt: "Pass an integer 0 or 1 as the third argument of ROUND().",
        Examples:
        [
            new RuleDocExample(
                Title: "RoundFractionalFunction",
                NoncompliantSql: "SELECT ROUND(12.39, 1, 0.9);",
                NoncompliantExplanation: "Truncates 0.9 to 0 and rounds to 12.40.",
                CompliantSql: "SELECT ROUND(12.39, 1, CAST(ROUND(CAST(0.9 AS DECIMAL(38, 10)), 0) AS INT));",
                CompliantExplanation: "Rounds the mode flag explicitly."),
        ]);

    public static RuleDocContent PatindexNullTextReturnsZero { get; } = new(
        WhyItMatters: "PATINDEX(pattern, CAST(NULL AS TEXT)) silently returns 0 instead of NULL, unlike NTEXT and VARCHAR(MAX).",
        HowToFixIt: "Avoid legacy TEXT or guard NULL values explicitly.",
        Examples:
        [
            new RuleDocExample(
                Title: "PatindexNullTextReturnsZero",
                NoncompliantSql: "SELECT PATINDEX('%a%', CAST(NULL AS TEXT));",
                NoncompliantExplanation: "Silently returns 0 instead of NULL.",
                CompliantSql: "SELECT CAST(NULL AS INT);",
                CompliantExplanation: "Preserves NULL semantics."),
        ]);

    public static RuleDocContent JsonModifyNativeNullPath { get; } = new(
        WhyItMatters: "JSON_MODIFY on a native JSON value with a NULL path silently returns the unchanged JSON document instead of NULL.",
        HowToFixIt: "Guard NULL paths explicitly before calling JSON_MODIFY.",
        Examples:
        [
            new RuleDocExample(
                Title: "JsonModifyNativeNullPath",
                NoncompliantSql: "SELECT JSON_MODIFY(CAST('{\"a\":1}' AS JSON), CAST(NULL AS NVARCHAR(20)), 2);",
                NoncompliantExplanation: "Returns {\"a\":1} instead of NULL.",
                CompliantSql: "SELECT CAST(NULL AS JSON);",
                CompliantExplanation: "Preserves NULL semantics."),
        ]);

    public static RuleDocContent StringAggNullSeparator { get; } = new(
        WhyItMatters: "STRING_AGG treats a NULL separator as an empty string and concatenates all values instead of propagating NULL.",
        HowToFixIt: "Pass '' explicitly if empty concatenation is desired, or guard NULL separators.",
        Examples:
        [
            new RuleDocExample(
                Title: "StringAggNullSeparator",
                NoncompliantSql: "SELECT STRING_AGG(v, CAST(NULL AS VARCHAR(10))) FROM (VALUES ('a'), ('b')) AS t(v);",
                NoncompliantExplanation: "Returns 'ab' instead of NULL.",
                CompliantSql: "SELECT CAST(NULL AS VARCHAR(MAX));",
                CompliantExplanation: "Preserves NULL semantics."),
        ]);

    public static RuleDocContent NcharLoneSurrogate { get; } = new(
        WhyItMatters: "NCHAR() accepts code points 55296..57343 (0xD800..0xDFFF), producing an unpaired UTF-16 surrogate half.",
        HowToFixIt: "Pass a valid Unicode scalar value outside 0xD800..0xDFFF or use NCHAR(65533).",
        Examples:
        [
            new RuleDocExample(
                Title: "NcharLoneSurrogate",
                NoncompliantSql: "SELECT NCHAR(55296);",
                NoncompliantExplanation: "Produces an unpaired UTF-16 high surrogate.",
                CompliantSql: "SELECT NCHAR(65533);",
                CompliantExplanation: "Produces the valid replacement character U+FFFD."),
        ]);

    public static RuleDocContent RegexpReplaceEmptyPattern { get; } = new(
        WhyItMatters: "REGEXP_REPLACE() with an empty string pattern silently returns the input unchanged instead of inserting the replacement.",
        HowToFixIt: "Use a non-empty pattern or CONCAT/STUFF explicitly.",
        Examples:
        [
            new RuleDocExample(
                Title: "RegexpReplaceEmptyPattern",
                NoncompliantSql: "SELECT REGEXP_REPLACE('abc', '', 'X');",
                NoncompliantExplanation: "Silently returns 'abc'.",
                CompliantSql: "SELECT CONCAT('X', 'abc');",
                CompliantExplanation: "Performs the insertion explicitly."),
        ]);

    public static RuleDocContent RegexpLikeUnicodePatternOnVarChar { get; } = new(
        WhyItMatters: "REGEXP_LIKE converts a Unicode pattern to non-Unicode VARCHAR when the input text is non-MAX VARCHAR/CHAR, turning unrepresentable characters into regex '?' quantifiers.",
        HowToFixIt: "Cast the input text to NVARCHAR(MAX) so the pattern is evaluated as Unicode.",
        Examples:
        [
            new RuleDocExample(
                Title: "RegexpLikeUnicodePatternOnVarChar",
                NoncompliantSql: "SELECT CASE WHEN REGEXP_LIKE(CAST('' AS VARCHAR(20)), N'^a中') THEN 1 ELSE 0 END;",
                NoncompliantExplanation: "Converts N'^a中' to '^a?' and matches the empty string.",
                CompliantSql: "SELECT CASE WHEN REGEXP_LIKE(CAST(CAST('' AS VARCHAR(20)) AS NVARCHAR(MAX)), N'^a中') THEN 1 ELSE 0 END;",
                CompliantExplanation: "Preserves Unicode in the pattern and does not match ''."),
        ]);

    public static RuleDocContent StrNullDecimalAsZero { get; } = new(
        WhyItMatters: "STR(number, length, NULL) treats a NULL decimal count as 0 and returns a formatted integer instead of NULL.",
        HowToFixIt: "Guard NULL decimal arguments or return CAST(NULL AS VARCHAR(8000)).",
        Examples:
        [
            new RuleDocExample(
                Title: "StrNullDecimalAsZero",
                NoncompliantSql: "SELECT STR(1.5, 5, NULL);",
                NoncompliantExplanation: "Returns '    2' instead of NULL.",
                CompliantSql: "SELECT CAST(NULL AS VARCHAR(8000));",
                CompliantExplanation: "Preserves NULL semantics."),
        ]);

    public static RuleDocContent FormatMessageNullArgAsText { get; } = new(
        WhyItMatters: "FORMATMESSAGE() substitutes the literal text '(null)' for NULL arguments in %s placeholders instead of returning NULL.",
        HowToFixIt: "Guard NULL arguments before calling FORMATMESSAGE().",
        Examples:
        [
            new RuleDocExample(
                Title: "FormatMessageNullArgAsText",
                NoncompliantSql: "SELECT FORMATMESSAGE('val=%s', CAST(NULL AS VARCHAR(10)));",
                NoncompliantExplanation: "Returns 'val=(null)' instead of NULL.",
                CompliantSql: "SELECT CAST(NULL AS NVARCHAR(MAX));",
                CompliantExplanation: "Preserves NULL semantics."),
        ]);

    public static RuleDocContent UnicodeSurrogateSplit { get; } = new(
        WhyItMatters: "Under non-_SC collations, UNICODE(), LEFT(), RIGHT(), and SUBSTRING() count UTF-16 code units rather than Unicode scalar values, splitting supplementary characters into lone surrogates.",
        HowToFixIt: "Apply a supplementary-character-aware (_SC) collation.",
        Examples:
        [
            new RuleDocExample(
                Title: "UnicodeSurrogateSplit",
                NoncompliantSql: "SELECT UNICODE(N'😀' COLLATE Latin1_General_100_CI_AS);",
                NoncompliantExplanation: "Returns the high surrogate 55357 instead of 128512.",
                CompliantSql: "SELECT UNICODE(N'😀' COLLATE Latin1_General_100_CI_AS_SC);",
                CompliantExplanation: "Returns the full Unicode scalar value 128512."),
        ]);
}
