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
}
