namespace SilentScan.Core.Predicates;

public enum WriteLossKind
{
    UnicodeToNonUnicodeReplacement,

    ApproximateToExactTruncation,

    NumericScaleNarrowing,

    TemporalPrecisionLoss,

    LengthTruncation,

    TemporalScaleNarrowing,

    TemporalOffsetDropped,

    SmallDateTimeRounding,

    ExactToApproximatePrecisionLoss,

    NumericToBit,

    TextConversionPrecisionLoss,

    ConcatenationTruncation,

    QuoteNameNull,

    LikeRangeMatchesBeyondAscii,

    StrOutputLoss,

    PercentileContRounding,

    ProductScaleNarrowing,

    BinaryChecksumIgnoredArgument,

    FormatMinutesAsMonth,

    FormatMessageTruncation,

    JsonValueNull,

    OpenJsonTruncation,

    MoneyDivision,

    DateAddFractionDropped,

    DateAddNoEffect,

    DecimalScaleCut,

    PowerResultTruncated,

    ShiftClearsAllBits,

    CharacterCodeNull,

    TryConversionNullUnderNumericRoundAbort,

    BlankTextConvertedToDefault,

    MoneyTextCommaIgnored,
}
