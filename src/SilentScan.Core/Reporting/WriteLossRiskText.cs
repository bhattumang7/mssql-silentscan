using SilentScan.Core.Predicates;

namespace SilentScan.Core.Reporting;

internal static class WriteLossRiskText
{
    private static readonly Dictionary<WriteLossKind, (string Summary, string Sentence)> Texts = new()
    {
        [WriteLossKind.UnicodeToNonUnicodeReplacement] = (
            "Unicode characters outside the target's codepage become '?'",
            "characters outside the target collation's codepage are silently replaced with a best-fit character or '?'"),
        [WriteLossKind.ApproximateToExactTruncation] = (
            "fractional part silently dropped (integer target) or rounded (decimal or money target)",
            "the fractional part is silently dropped for an integer target and rounded to the target's scale for a decimal or money target"),
        [WriteLossKind.NumericScaleNarrowing] = (
            "digits past the target's scale silently lost",
            "digits past the target's scale are silently lost"),
        [WriteLossKind.TemporalPrecisionLoss] = (
            "the date or the time-of-day is silently dropped",
            "the date or the time-of-day is silently dropped"),
        [WriteLossKind.LengthTruncation] = (
            "characters/bytes past the target's length silently dropped",
            "characters/bytes past the target's declared length are silently dropped, and an integer that does not fit becomes '*'"),
        [WriteLossKind.TemporalScaleNarrowing] = (
            "fractional-second digits silently rounded away",
            "fractional-second digits past the target's precision are silently rounded away"),
        [WriteLossKind.TemporalOffsetDropped] = (
            "UTC offset silently dropped",
            "the UTC offset is silently dropped, keeping the local date/time digits unchanged"),
        [WriteLossKind.SmallDateTimeRounding] = (
            "seconds silently rounded to the nearest minute",
            "the seconds and fractional seconds are silently rounded to the nearest minute"),
        [WriteLossKind.ExactToApproximatePrecisionLoss] = (
            "digits beyond what the approximate target keeps are silently lost",
            "digits beyond what the approximate target keeps are silently lost"),
        [WriteLossKind.NumericToBit] = (
            "every non-zero number is silently stored as 1",
            "every non-zero number is silently stored as 1"),
        [WriteLossKind.TextConversionPrecisionLoss] = (
            "digits or seconds the default text form leaves out are silently lost",
            "digits or seconds the default text form leaves out are silently lost"),
        [WriteLossKind.ConcatenationTruncation] = (
            "text past 8000 bytes of a concatenation is silently cut off",
            "text past 8000 bytes of a concatenation is silently cut off before it reaches the target"),
        [WriteLossKind.QuoteNameNull] = (
            "a value longer than 128 characters silently becomes NULL",
            "a value longer than 128 characters silently turns the result into NULL"),
        [WriteLossKind.LikeRangeMatchesBeyondAscii] = (
            "a LIKE range also matches characters beyond the ones it spells out",
            "the range also matches characters beyond the ones it spells out"),
        [WriteLossKind.BinaryChecksumIgnoredArgument] = (
            "BINARY_CHECKSUM silently skips this argument",
            "BINARY_CHECKSUM ignores xml, text, ntext and image values, so changes to them are missed"),
        [WriteLossKind.ProductScaleNarrowing] = (
            "PRODUCT silently drops decimal places past the sixth",
            "PRODUCT converts to scale 6 and silently drops the remaining decimal places"),
        [WriteLossKind.PercentileContRounding] = (
            "PERCENTILE_CONT silently rounds values through FLOAT",
            "PERCENTILE_CONT computes in FLOAT and silently rounds values with more than 15 digits"),
        [WriteLossKind.StrOutputLoss] = (
            "asterisks or rounded digits are silently printed",
            "STR silently prints asterisks or rounds away digits"),
        [WriteLossKind.FormatMinutesAsMonth] = (
            "minutes are printed where the month was meant",
            "mm in the format prints minutes, not the month"),
        [WriteLossKind.FormatMessageTruncation] = (
            "text past 2047 characters is silently cut",
            "the formatted message is silently cut at 2047 characters"),
        [WriteLossKind.JsonValueNull] = (
            "a long value silently becomes NULL",
            "a value longer than 4000 characters is silently returned as NULL"),
        [WriteLossKind.OpenJsonTruncation] = (
            "a longer JSON value is silently cut",
            "a JSON value longer than the declared column is silently cut"),
        [WriteLossKind.MoneyDivision] = (
            "the quotient keeps four decimals",
            "the quotient silently keeps only four decimal places"),
        [WriteLossKind.DateAddFractionDropped] = (
            "the fraction is silently lost",
            "DATEADD takes a whole number, so the fraction is silently cut, or rounded when the number is money"),
        [WriteLossKind.DateAddNoEffect] = (
            "the value is silently unchanged",
            "the amount is finer than the date type can hold, so the value is silently unchanged"),
        [WriteLossKind.PowerResultTruncated] = (
            "the fraction is silently dropped",
            "POWER returns the base type, so the fractional part of the result is silently dropped"),
        [WriteLossKind.ShiftClearsAllBits] = (
            "every bit is silently shifted out",
            "the shift count is at least the width of the type, so the result is silently zero"),
        [WriteLossKind.CharacterCodeNull] = (
            "the character silently becomes NULL",
            "the code has no character here, so the function silently returns NULL"),
        [WriteLossKind.TryConversionNullUnderNumericRoundAbort] = (
            "every value silently becomes NULL",
            "NUMERIC_ROUNDABORT is on, so the conversion silently returns NULL for every value instead of rounding it"),
        [WriteLossKind.BlankTextConvertedToDefault] = (
            "an empty or blank string silently becomes zero or 1900-01-01",
            "an empty or blank string is silently converted to 0, or to 1900-01-01 for a date or time type, with no error"),
        [WriteLossKind.MoneyTextCommaIgnored] = (
            "a comma in the text is silently ignored",
            "every comma in the text is silently ignored, so '1,5' becomes 15.0000"),
        [WriteLossKind.DecimalScaleCut] = (
            "decimal places are silently dropped",
            "the result type silently keeps fewer decimal places than the operands"),
    };

    public static string Summary(WriteLossKind kind) => Texts.TryGetValue(kind, out var text) ? text.Summary : kind.ToString();

    public static string Sentence(WriteLossKind kind) => Texts.TryGetValue(kind, out var text) ? text.Sentence : kind.ToString();
}
