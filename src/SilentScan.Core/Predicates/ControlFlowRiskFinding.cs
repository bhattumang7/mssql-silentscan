using System.Text.Json.Serialization;
using SilentScan.Core.Rules;

namespace SilentScan.Core.Predicates;

public enum ControlFlowRiskFindingKind
{
    DirtyReadIsolationHint,

    ReadCommittedLockRevertsRowVersioning,


    LegacyIdentityIntrinsic,

    CaseExpressionMissingElse,

    NonDeterministicCaseInput,

    GlobalReadAfterResettingStatement,

    SubqueryColumnBindsToOuterQuery,

    LikeOnDateTimeDigitPattern,

    InsertTopIgnoresOrderBy,

    LagLeadDefaultConverted,

    DateTimeFloorByIntegerCast,

    ChooseNondeterministicIndex,

    DynamicSetHasNoEffect,

    IntegerRadiansDegrees,

    CaseChangeUtf8ExpansionEmpties,

    UnsizedCastCutsText,

    UnsizedDecimalDropsFraction,

    UnpivotDropsNullRows,

    SetTextSizeSilentCap,

    VectorPropertyUnknownName,

    DateNameLanguageDependent,

    SetForcePlanFreezesJoinOrder,

    NonDeterministicOperandCopied,

    BranchTypeMergeLoss,

    AggregateDecimalScaleCut,

    OrderByNameBindsToConvertedAlias,

    SubqueryColumnComparedWithItself,

    IntegerAverageConvertedToFraction,

    IntegerDivisionConvertedToFraction,

    IntegerQuotientRounded,

    BulkInsertSkipsTriggers,

    IsNumericAcceptsNonNumbers,

    ColonFractionReadAsMilliseconds,

    ToDateTimeOffsetRelabels,

    EmptyStringComparedAsZero,

    HashOfNarrowAndUnicodeTextCompared,

    RandSameForEveryRow,

    TrailingSpaceSeparatorCutByLen,

    IntegerQuotientComparedWithFraction,

    FormatReturnsNull,

    HexTextTruncated,

    OpaqueBytesCastToText,

    ScopeIdentityAfterInsertWithoutIdentity,

    MoneyMultiplicationRounded,

    StringBuiltinNullForLiteral,

    RandSequentialSeed,

    HashBytesUnknownAlgorithm,
    UnistrOutOfRangeCodePoint,
    ProcOutputKeywordOmitted,
    ColumnsUpdatedByteOrder,
    CryptoFunctionNullOverwritesColumn,
    EomonthNullMonthAsZero,
    DecompressEmptyBinaryNoError,

    SetBitInvalidValue,
    StuffNullReplacementDeletesChars,
    RoundNullFunctionIgnored,
    MoneyLiteralRounding,
    DateTimeFromPartsMsRounding,
    TryParseIntAcceptsZeroFraction,
    StrOutOfRangeReturnsNull,
    Base64EncodeNullUrlSafe,
    RegexpInstrNullOption,
    DateBucketFractionalWidth,
    RoundFractionalFunction,
    PatindexNullTextReturnsZero,
    JsonModifyNativeNullPath,
    StringAggNullSeparator,
    NcharLoneSurrogate,
    RegexpReplaceEmptyPattern,
    RegexpLikeUnicodePatternOnVarChar,
    StrNullDecimalAsZero,
    FormatMessageNullArgAsText,
    UnicodeSurrogateSplit,
    QuotenameInvalidQuoteReturnsNull,
    ChangeTrackingMaskNullArgs,
    VerifySignedNullReturnsZero,
    TextvalidNullReturnsZero,
    TryParseFloatRejectsThousands,
    TryParseTimeOnlyDefaultsToday,
    ForXmlMissingType,
    ReverseSplitsSurrogates,
    RaiserrorLowSeverityLeavesErrorZero,
    ProcedureReturnCoerced,
    SetRowCountWithoutOrderBy,
    CursorLoopReadsAnotherFetchStatus,
    BulkInsertSkipsConstraints,
    DateDiffCountsUtcBoundaries,
    NoExecSkipsRestOfModule,

    ParseShiftsOffsetToHostTime,

    DateBucketOffsetBucketsInUtc,

    GenerateSeriesAlwaysEmpty,

    TryParseDecimalOverPrecision,

    ChangeTrackingMaskWithoutColumnTracking,

    CollateChangesCodePage,

    BackslashNewlineRemoved,

    LikeNeverMatchesNumericText,

    FormatPrecisionTakenAsCustom,

    FuzzyMatchIgnoresCaseInsensitivity,

    FormatMessageSpecifierTypeMismatch,

    Utf8ColumnComparedWithCodePageLiteral,

    TertiaryWeightsAlwaysNull,

    RepeatedNextValueInOneRow,

    DistinctAggregatesReadInputTwice,

    RepeatedScalarSubquery,

    FormatMessageSystemNumberIsNull,

    GeographyBufferIgnored,

    FractionTruncatedByIntegerArgument,

    GenerateSeriesEstimatesFiftyRows,

    AggregateNotPushedIntoColumnstoreScan,

    FormatMessageCutsLongFormat,
}

public sealed record ControlFlowRiskFinding(
    ControlFlowRiskFindingKind Kind,
    string ModuleQualifiedName,
    [property: JsonIgnore] string SourcePath,
    [property: JsonIgnore] int Line,
    [property: JsonIgnore] int Column,
    string DetailText,
    FindingConfidence Confidence = FindingConfidence.Medium,
    SourceSpan? DynamicSqlCallSite = null,
    [property: JsonIgnore] string? RewritableFragmentText = null,
    [property: JsonIgnore] int? FragmentOffsetInModule = null,
    [property: JsonIgnore] string ReplacementFragmentText = "",
    [property: JsonIgnore] string? BaselineFragmentText = null) : IRelocatableFinding<ControlFlowRiskFinding>, IFinding
{
    public string RuleId { get; } = FindingRuleIds.ControlFlowRiskRuleId(Kind);

    public SourceSpan Location => new(SourcePath, Line, Column);
    int IRelocatableFinding.PositionColumn => Column;

    ControlFlowRiskFinding IRelocatableFinding<ControlFlowRiskFinding>.Relocated(SourceSpan span, SourceSpan? callSite, FindingConfidence confidence) =>
        this with { SourcePath = span.SourcePath, Line = span.Line, Column = span.Column, DynamicSqlCallSite = callSite, Confidence = confidence };
}

