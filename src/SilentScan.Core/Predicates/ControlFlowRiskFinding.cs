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
    ProcedureReturnCoerced,
    SetRowCountWithoutOrderBy,
    CursorLoopReadsAnotherFetchStatus,
    BulkInsertSkipsConstraints,
    DateDiffCountsUtcBoundaries,
    NoExecSkipsRestOfModule,
    SetTextSizeSilentCap,
    SetFmtOnlyOrParseOnlySkipsExecution,
    SetArithIgnoreSuppressesWarnings,
    SetForcePlanFreezesJoinOrder,
    NestedBeginTranWithMarkIgnored,
    SpGetAppLockPitfall,
    SpSendDbMailPitfall,
    SystemProcAntiPattern,
    UnpivotDropsNullRows,
    ForXmlMissingType,
    ProductDecimalScaleNarrowed,
    VectorPropertyUnknownName,
    GenerateSeriesEmptyRange,
    GenerateSeriesFixedEstimateBelow170,
    DateBucketUtcOrNullOrigin,
    JsonObjectAggDuplicateKey,
    DifferenceUsesLegacySoundex,
    DateTimeFromPartsMsRounding,
    DateNameLanguageDependent,
    ReverseSplitsSurrogates,
    FuzzyMatchCollationBlind,
    FloatLiteralUnderflow,
    TryParseAndFormatPitfalls,
    SpatialPrecisionAndNoOp,
    TempTableForeignKeySkipped,
    TempTableDbPrefixIgnored,
    LocalJoinHintForcesOrder,
    ViewIndexHintIgnored,
    AutoParamRecompileHintIgnored,
    IndexDisableCascade,
    IndexReorganizeInUserTransaction,
    HeapRebuildIndexOptionsIgnored,
    PartitioningDdlWarning,
    FullTextSilentWarning,
    ExternalRestUserAgentOverwritten,
    ColumnstoreBatchPushdownDisqualifier,
    OptimizedLockingLaqDisqualified,
    EomonthNullMonthAsZero,
    RlsBlockPredicateBypassedByInsteadOfTrigger,
    RlsFilterPredicateSilentDmlNoop,
    DdmPersistedByInsertOrSelectInto,
    CollateCodePageCorruption,
    StringLiteralBackslashNewlineContinuation,
    MoneyLiteralRounding,
    LikeOnNonStringStyleZero,
    RepeatedNextValueForSameSequence,
    RaiserrorLowSeverityLeavesErrorZero,
    BuiltinIntArgTruncated,
    MultipleDistinctAggregatesReread,
    RepeatedScalarSubqueryOrExists,
    UniqueKeyUpdateWideSpool,
    DecompressEmptyBinaryNoError,
    SetBitBinaryCoercesInvalidBit,
    RoundNullFunctionIgnored,
    RegexpInstrNullReturnOptionIgnored,
    Base64EncodeNullUrlSafeIgnored,
    MoneyOrDecimalAnglePrecisionLoss,
    ChangeCaseUtf8ExpansionTruncatesToEmpty,
    StuffNullReplacementDeletesChars,
    XmlSchemaFacetWarning,
    VectorZeroNormSilentResult,
    ConvertXmlStripsDoctypeDtd,
    DdmBypassedByIndexedViewNoExpand,
    BinaryChecksumDropsNonComparableOrNull,
    CursorDowngradedByOptionsOrTrigger,
    FastForwardCursorTempdbWorktable,
    NoParallelForJsonIndexUpdate,
    LobSelfReferencingDml,
    MstvfWithNonConstantArgument,
    WideExchangeColumnLimit,
    TablockInsertWithNciForcedSerial,
    BatchModeWindowOrSortDisqualifier,
    ProcOutputKeywordOmitted,
    ColumnsUpdatedIntegerConversion,
    CryptoFunctionNullOverwritesColumn,
    PermissionAllIsNotEveryPermission,
    SequenceCacheOneBecomesNoCache,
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

