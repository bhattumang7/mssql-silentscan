using SilentScan.Core.Predicates;
namespace SilentScan.Core.Rules;

public static class FindingRuleIds
{
    public const string ExpressionDerivedRuleId = "silentscan/lineage/expression-derived-column";
    public const string WriteLossUnicodeReplacementRuleId = "silentscan/write-loss/unicode-to-non-unicode";
    public const string WriteLossApproximateTruncationRuleId = "silentscan/write-loss/approximate-to-exact-truncation";
    public const string WriteLossNumericScaleNarrowingRuleId = "silentscan/write-loss/numeric-scale-narrowing";
    public const string WriteLossTemporalPrecisionLossRuleId = "silentscan/write-loss/temporal-precision-loss";
    public const string WriteLossLengthTruncationRuleId = "silentscan/write-loss/length-truncation";
    public const string WriteLossTemporalScaleNarrowingRuleId = "silentscan/write-loss/temporal-scale-narrowing";
    public const string WriteLossTemporalOffsetDroppedRuleId = "silentscan/write-loss/temporal-offset-dropped";
    public const string WriteLossSmallDateTimeRoundingRuleId = "silentscan/write-loss/smalldatetime-rounding";
    public const string WriteLossExactToApproximateRuleId = "silentscan/write-loss/exact-to-approximate-precision-loss";
    public const string WriteLossNumericToBitRuleId = "silentscan/write-loss/numeric-to-bit";
    public const string WriteLossTextConversionRuleId = "silentscan/write-loss/text-conversion-precision-loss";
    public const string WriteLossConcatenationTruncationRuleId = "silentscan/write-loss/concatenation-truncation";
    public const string WriteLossQuoteNameNullRuleId = "silentscan/write-loss/quotename-null";
    public const string WriteLossLikeRangeRuleId = "silentscan/predicates/like-range-matches-other-characters";
    public const string WriteLossStrOutputRuleId = "silentscan/string-builtin/str-silent-loss";
    public const string WriteLossPercentileContRoundingRuleId = "silentscan/write-loss/percentile-cont-rounding";
    public const string WriteLossProductScaleRuleId = "silentscan/write-loss/product-decimal-scale";
    public const string WriteLossBinaryChecksumIgnoredRuleId = "silentscan/write-loss/binary-checksum-ignored-argument";
    public const string WriteLossFormatMinutesRuleId = "silentscan/string-builtin/format-minutes-as-month";
    public const string WriteLossFormatMessageRuleId = "silentscan/string-builtin/formatmessage-truncated";
    public const string WriteLossJsonValueNullRuleId = "silentscan/json-builtin/json-value-long-result-null";
    public const string WriteLossOpenJsonRuleId = "silentscan/json-builtin/openjson-column-truncated";
    public const string WriteLossPowerResultRuleId = "silentscan/write-loss/power-result-truncated";
    public const string WriteLossShiftClearsAllBitsRuleId = "silentscan/write-loss/shift-clears-all-bits";
    public const string WriteLossBlankTextRuleId = "silentscan/write-loss/blank-text-converted-to-default";
    public const string WriteLossMoneyTextCommaRuleId = "silentscan/write-loss/money-text-comma-ignored";
    public const string WriteLossCharacterCodeNullRuleId = "silentscan/write-loss/character-code-returns-null";
    public const string WriteLossMoneyDivisionRuleId = "silentscan/write-loss/money-division-precision-loss";
    public const string WriteLossDateAddFractionRuleId = "silentscan/date-builtin/dateadd-fraction-dropped";
    public const string WriteLossDateAddNoEffectRuleId = "silentscan/date-builtin/dateadd-below-precision";
    public const string WriteLossTryConversionRoundAbortRuleId = "silentscan/write-loss/numeric-roundabort-try-conversion-null";
    public const string WriteLossDecimalScaleRuleId = "silentscan/write-loss/decimal-scale-cut";
    public const string QueryAntiPatternChecksumComparisonRuleId = "silentscan/query/checksum-comparison";
    public const string TvfFenceCorrelatedApplyRuleId = "silentscan/tvf-fence/correlated-apply";
    public const string TvfFenceNestedUnderViewOrTvfRuleId = "silentscan/tvf-fence/nested-under-view-or-tvf";
    public const string ScalarUdfPredicateInvocationRuleId = "silentscan/scalar-udf/in-predicate";
    public const string ScalarUdfNestedUnderViewOrTvfRuleId = "silentscan/scalar-udf/nested-under-view-or-tvf";
    public const string ScalarUdfSchemaDependencyRuleId = "silentscan/scalar-udf/in-computed-column-or-constraint";
    public const string ScalarUdfProjectionInvocationRuleId = "silentscan/scalar-udf/in-select-or-expression";
    public const string ColumnAnsiPaddingOffRuleId = "silentscan/catalog/column-ansi-padding-off";
    public const string ProcCallArgumentMismatchRuleId = "silentscan/call-graph/argument-type-mismatch";
    public const string TvfCallArgumentMismatchRuleId = "silentscan/call-graph/tvf-argument-type-mismatch";
    public const string ScalarFunctionArgumentMismatchRuleId = "silentscan/call-graph/scalar-function-argument-type-mismatch";
    public const string ProcCallTableValuedArgumentMismatchRuleId = "silentscan/call-graph/table-valued-argument-column-mismatch";
    public const string SpExecuteSqlParameterMismatchRuleId = "silentscan/call-graph/sp-executesql-parameter-type-mismatch";
    public const string TemporalBoundaryPrecisionRuleId = "silentscan/correctness/between-end-of-period-boundary";
    public const string MaxTypedColumnMaxLengthRuleId = "silentscan/catalog/max-typed-column";
    public static string MaxTypedColumnRuleId(NonIndexableColumnFindingKind kind) => kind switch
    {
        NonIndexableColumnFindingKind.MaxLength => MaxTypedColumnMaxLengthRuleId,
        _ => throw new ArgumentOutOfRangeException(nameof(kind), kind, "Unhandled NonIndexableColumnFindingKind."),
    };
    public const string DynamicDataMaskingPredicateExposureRuleId = "silentscan/predicates/dynamic-data-masking-predicate-exposure";
    public const string DynamicDataMaskingComputedExpressionCollapseRuleId = "silentscan/predicates/dynamic-data-masking-computed-expression-collapse";
    public static string DynamicDataMaskingRuleId(DynamicDataMaskingFindingKind kind) => kind switch
    {
        DynamicDataMaskingFindingKind.PredicateExposure => DynamicDataMaskingPredicateExposureRuleId,
        DynamicDataMaskingFindingKind.ComputedExpressionCollapse => DynamicDataMaskingComputedExpressionCollapseRuleId,
        _ => throw new ArgumentOutOfRangeException(nameof(kind), kind, "Unhandled DynamicDataMaskingFindingKind."),
    };
    public const string FloatEqualityRuleId = "silentscan/predicates/float-equality";
    public const string DateTimeEqualityRuleId = "silentscan/correctness/datetime-datetime2-equality";
    public const string ConvertNullStyleRuleId = "silentscan/correctness/convert-null-style";
    public const string DatetimeSubsecondPartRuleId = "silentscan/correctness/datetime-subsecond-part";
    public const string DatetimeConversionRoundingRuleId = "silentscan/correctness/datetime-conversion-rounding";
    public const string FloatToDecimalDigitsRuleId = "silentscan/correctness/float-to-decimal-digits";
    public const string SmallmoneyProductSignRuleId = "silentscan/correctness/smallmoney-product-sign";
    public const string BigintRoundLengthRuleId = "silentscan/correctness/bigint-round-length";
    public const string StringBitSignOrSpaceRuleId = "silentscan/correctness/string-to-bit-sign-or-space";
    public const string XmlExistNullPolarityRuleId = "silentscan/correctness/xml-exist-null-polarity";
    public const string DbcsSubstringEmptyVsNullRuleId = "silentscan/correctness/dbcs-substring-empty-vs-null";
    public const string OpenXmlAliasDecimalScaleRuleId = "silentscan/correctness/openxml-alias-decimal-scale";
    public const string SoundexAlgorithmChangeRuleId = "silentscan/correctness/soundex-algorithm-change";
    public const string DateToStringLanguageRuleId = "silentscan/correctness/date-to-string-language";
    public const string MergeActionCollationRuleId = "silentscan/correctness/merge-action-collation";
    public const string MstvfFixedEstimateRuleId = "silentscan/perf/mstvf-fixed-estimate";
    public const string SpatialSridFilterBelow140RuleId = "silentscan/perf/spatial-srid-filter-below-140";
    public const string OrIndexUnionLimitBelow160RuleId = "silentscan/perf/or-index-union-limit-below-160";
    public const string NcciWideDmlBelow140RuleId = "silentscan/perf/ncci-wide-dml-below-140";
    public static string CompatibilityPerformanceRuleId(CompatibilityPerformanceKind kind) => kind switch
    {
        CompatibilityPerformanceKind.MstvfFixedEstimate => MstvfFixedEstimateRuleId,
        CompatibilityPerformanceKind.SpatialSridFilterConversion => SpatialSridFilterBelow140RuleId,
        CompatibilityPerformanceKind.OrIndexUnionLimitBelow160 => OrIndexUnionLimitBelow160RuleId,
        CompatibilityPerformanceKind.NcciWideDmlBelow140 => NcciWideDmlBelow140RuleId,
        _ => throw new ArgumentOutOfRangeException(nameof(kind), kind, "Unhandled CompatibilityPerformanceKind."),
    };
    public static string LevelSemanticsRuleId(LevelSemanticsKind kind) => kind switch
    {
        LevelSemanticsKind.ConvertNullStyle => ConvertNullStyleRuleId,
        LevelSemanticsKind.DatetimeSubsecondPart => DatetimeSubsecondPartRuleId,
        LevelSemanticsKind.DatetimeIntegerNoon or LevelSemanticsKind.DatetimeExactNumeric or LevelSemanticsKind.TimeToDatetimeCarry or LevelSemanticsKind.NumericToDatetimeFraction => DatetimeConversionRoundingRuleId,
        LevelSemanticsKind.FloatToDecimalDigits => FloatToDecimalDigitsRuleId,
        LevelSemanticsKind.SmallmoneyProductSign => SmallmoneyProductSignRuleId,
        LevelSemanticsKind.BigintRoundLength => BigintRoundLengthRuleId,
        LevelSemanticsKind.StringBitSignOrSpace => StringBitSignOrSpaceRuleId,
        LevelSemanticsKind.XmlExistNullPolarity => XmlExistNullPolarityRuleId,
        LevelSemanticsKind.DbcsSubstringEmptyVsNull => DbcsSubstringEmptyVsNullRuleId,
        LevelSemanticsKind.OpenXmlAliasDecimalScale => OpenXmlAliasDecimalScaleRuleId,
        LevelSemanticsKind.SoundexAlgorithmChange => SoundexAlgorithmChangeRuleId,
        LevelSemanticsKind.DateToStringLanguage => DateToStringLanguageRuleId,
        LevelSemanticsKind.MergeActionCollation => MergeActionCollationRuleId,
        _ => throw new ArgumentOutOfRangeException(nameof(kind), kind, "Unhandled LevelSemanticsKind."),
    };
    public const string ExactApproximateComparisonRuleId = "silentscan/predicates/exact-approximate-comparison";
    public const string FloatOrderDependentAggregateRuleId = "silentscan/predicates/float-order-dependent-aggregate";
    public const string IsNullReplacementValueTruncationRuleId = "silentscan/predicates/isnull-replacement-value-truncation";
    public const string MemoryOptimizedSchemaOnlyDurabilityRuleId = "silentscan/catalog/memory-optimized-schema-only-durability";
    public const string QueryAntiPatternTableVariableLowCompatEstimateRuleId = "silentscan/query/table-variable-low-compat-estimate";
    public const string QueryAntiPatternTableVariablePspSkipRuleId = "silentscan/query/table-variable-psp-skip";
    public const string QueryAntiPatternTableVariableStaleEstimateInLoopRuleId = "silentscan/query/table-variable-stale-estimate-in-loop";
    public const string QueryAntiPatternRbarSingleRowLoopDmlRuleId = "silentscan/query/rbar-single-row-loop-dml";
    public const string QueryAntiPatternCountStarVariableExistenceCheckRuleId = "silentscan/query/count-star-variable-existence-check";
    public const string QueryAntiPatternDistinctMaskingJoinFanoutRuleId = "silentscan/query/distinct-masking-join-fanout";
    public const string QueryAntiPatternUnqualifiedTableReferenceRuleId = "silentscan/query/unqualified-table-reference";
    public const string QueryAntiPatternMergeMissingHoldlockRuleId = "silentscan/query/merge-missing-holdlock";
    public const string QueryAntiPatternMultiRowInsertIgnoreDupKeyDropRuleId = "silentscan/query/multi-row-insert-ignore-dup-key-drop";
    public const string QueryAntiPatternCursorModelDowngradedRuleId = "silentscan/query/cursor-model-downgraded";
    public const string QueryAntiPatternTableVariableInFunctionEstimateRuleId = "silentscan/query/table-variable-in-table-function-estimate";
    public const string QueryAntiPatternGroupByAllRereadsRuleId = "silentscan/query/group-by-all-rereads";
    public const string QueryAntiPatternTempTableCacheDefeatedByDdlRuleId = "silentscan/query/temp-table-cache-defeated-by-ddl";
    public const string IndexCoverageKeyLookupProneIndexRuleId = "silentscan/index/key-lookup-prone";
    public const string TriggerCorrectnessMultiRowUnsafeSingleRowAssignmentRuleId = "silentscan/trigger/multi-row-unsafe-single-row-assignment";
    public const string TriggerCorrectnessMultiRowUnsafeKeyedDmlRuleId = "silentscan/trigger/multi-row-unsafe-keyed-dml";
    public const string TriggerCorrectnessInsteadOfInsertFilteredNoRejectPathRuleId = "silentscan/trigger/instead-of-insert-filtered-no-reject-path";
    public const string TriggerCorrectnessUpdateFunctionWithoutValueComparisonRuleId = "silentscan/trigger/update-function-without-value-comparison";
    public const string UnderLengthParameterRuleId = "silentscan/predicates/under-length-parameter";
    public const string AnsiPaddingMismatchRuleId = "silentscan/predicates/ansi-padding-mismatch";
    public const string CatchAllPredicateRuleId = "silentscan/predicates/catch-all-parameter";
    public const string LocalVariablePredicateRuleId = "silentscan/predicates/local-variable-predicate";
    public const string FilteredIndexParameterMismatchRuleId = "silentscan/predicates/filtered-index-parameter-mismatch";
    public const string ParameterReassignmentPredicateRuleId = "silentscan/predicates/reassigned-parameter";
    public const string DeprecatedSyntaxEqualsNullComparisonRuleId = "silentscan/deprecated-syntax/equals-null-comparison";
    public const string DeprecatedSyntaxNotEqualsNullComparisonRuleId = "silentscan/deprecated-syntax/not-equals-null-comparison";
    public const string ControlFlowRiskDirtyReadIsolationHintRuleId = "silentscan/control-flow/dirty-read-isolation-hint";
    public const string ControlFlowRiskReadCommittedLockRevertsRowVersioningRuleId = "silentscan/control-flow/read-committed-lock-reverts-row-versioning";
    public const string ControlFlowRiskLegacyIdentityIntrinsicRuleId = "silentscan/control-flow/legacy-identity-intrinsic";
    public const string ControlFlowRiskCaseExpressionMissingElseRuleId = "silentscan/control-flow/case-expression-missing-else";
    public const string ControlFlowRiskNonDeterministicCaseInputRuleId = "silentscan/control-flow/non-deterministic-case-input";
    public const string ControlFlowRiskGlobalReadAfterResettingStatementRuleId = "silentscan/control-flow/global-read-after-resetting-statement";
    public const string ControlFlowRiskSubqueryColumnBindsToOuterQueryRuleId = "silentscan/correctness/subquery-column-binds-to-outer-query";
    public const string ControlFlowRiskLikeOnDateTimeDigitPatternRuleId = "silentscan/predicates/like-on-datetime-digit-pattern";
    public const string ControlFlowRiskInsertTopIgnoresOrderByRuleId = "silentscan/correctness/insert-top-ignores-order-by";
    public const string ControlFlowRiskProcedureReturnCoercedRuleId = "silentscan/correctness/procedure-return-coerced";
    public const string ControlFlowRiskSetRowCountWithoutOrderByRuleId = "silentscan/correctness/set-rowcount-without-order-by";
    public const string ControlFlowRiskCursorLoopReadsAnotherFetchStatusRuleId = "silentscan/correctness/cursor-loop-reads-another-fetch-status";
    public const string ControlFlowRiskBulkInsertSkipsConstraintsRuleId = "silentscan/correctness/bulk-insert-skips-constraints";
    public const string ControlFlowRiskLagLeadDefaultConvertedRuleId = "silentscan/write-loss/lag-lead-default-converted";
    public const string ControlFlowRiskDateTimeFloorByIntegerCastRuleId = "silentscan/correctness/datetime-floor-by-integer-cast";
    public const string ControlFlowRiskChooseNondeterministicIndexRuleId = "silentscan/correctness/choose-nondeterministic-index";
    public const string ControlFlowRiskDynamicSetHasNoEffectRuleId = "silentscan/correctness/dynamic-set-has-no-effect-on-caller";
    public const string ControlFlowRiskIntegerRadiansDegreesRuleId = "silentscan/write-loss/integer-radians-degrees";
    public const string ControlFlowRiskCaseChangeUtf8ExpansionEmptiesRuleId = "silentscan/write-loss/case-change-utf8-empties";
    public const string ControlFlowRiskUnsizedCastCutsTextRuleId = "silentscan/write-loss/unsized-cast-cuts-text";
    public const string ControlFlowRiskUnsizedDecimalDropsFractionRuleId = "silentscan/write-loss/unsized-decimal-drops-fraction";
    public const string ControlFlowRiskUnpivotDropsNullRowsRuleId = "silentscan/correctness/unpivot-drops-null-rows";
    public const string ControlFlowRiskSetTextSizeSilentCapRuleId = "silentscan/write-loss/set-textsize-silent-cap";
    public const string ControlFlowRiskVectorPropertyUnknownNameRuleId = "silentscan/correctness/vectorproperty-unknown-name";
    public const string ControlFlowRiskDateNameLanguageDependentRuleId = "silentscan/correctness/datename-language-dependent";
    public const string ControlFlowRiskSetForcePlanFreezesJoinOrderRuleId = "silentscan/perf/set-forceplan-join-order";
    public const string ControlFlowRiskNonDeterministicOperandCopiedRuleId = "silentscan/correctness/non-deterministic-operand-copied";
    public const string ControlFlowRiskBranchTypeMergeLossRuleId = "silentscan/write-loss/branch-type-merge";
    public const string ControlFlowRiskAggregateDecimalScaleCutRuleId = "silentscan/write-loss/aggregate-decimal-scale-cut";
    public const string ControlFlowRiskOrderByNameBindsToConvertedAliasRuleId = "silentscan/correctness/order-by-name-binds-to-converted-alias";
    public const string ControlFlowRiskSubqueryColumnComparedWithItselfRuleId = "silentscan/correctness/subquery-column-compared-with-itself";
    public const string ControlFlowRiskIntegerAverageConvertedToFractionRuleId = "silentscan/write-loss/integer-average-converted-to-fraction";
    public const string ControlFlowRiskIntegerDivisionConvertedToFractionRuleId = "silentscan/write-loss/integer-division-converted-to-fraction";    public const string NotInNullableSubqueryRuleId = "silentscan/correctness/not-in-nullable-subquery";
    public const string ControlFlowRiskIntegerQuotientRoundedRuleId = "silentscan/write-loss/integer-quotient-rounded";
    public const string ControlFlowRiskBulkInsertSkipsTriggersRuleId = "silentscan/correctness/bulk-insert-skips-triggers";
    public const string ControlFlowRiskIsNumericAcceptsNonNumbersRuleId = "silentscan/correctness/isnumeric-filter-accepts-non-numbers";
    public const string ControlFlowRiskColonFractionReadAsMillisecondsRuleId = "silentscan/correctness/colon-fraction-read-as-milliseconds";
    public const string ControlFlowRiskDateDiffCountsUtcBoundariesRuleId = "silentscan/correctness/datediff-datetimeoffset-counts-utc-boundaries";
    public const string ControlFlowRiskNoExecSkipsRestOfModuleRuleId = "silentscan/correctness/set-noexec-skips-rest-of-module";
    public const string ControlFlowRiskParseShiftsOffsetToHostTimeRuleId = "silentscan/write-loss/parse-offset-shifted";
    public const string ControlFlowRiskDateBucketOffsetBucketsInUtcRuleId = "silentscan/correctness/date-bucket-offset-utc";
    public const string ControlFlowRiskGenerateSeriesAlwaysEmptyRuleId = "silentscan/correctness/generate-series-empty";
    public const string ControlFlowRiskFormatPrecisionTakenAsCustomRuleId = "silentscan/correctness/format-precision-custom";
    public const string ControlFlowRiskLikeNeverMatchesNumericTextRuleId = "silentscan/correctness/like-numeric-text";
    public const string ControlFlowRiskBackslashNewlineRemovedRuleId = "silentscan/correctness/backslash-newline-literal";
    public const string ControlFlowRiskCollateChangesCodePageRuleId = "silentscan/correctness/collate-code-page";
    public const string ControlFlowRiskChangeTrackingMaskWithoutColumnTrackingRuleId = "silentscan/correctness/change-tracking-mask-without-column-tracking";
    public const string ControlFlowRiskTryParseDecimalOverPrecisionRuleId = "silentscan/correctness/try-parse-decimal-over-38-digits";
    public const string ControlFlowRiskFuzzyMatchIgnoresCaseInsensitivityRuleId = "silentscan/correctness/fuzzy-match-case";
    public const string ControlFlowRiskFormatMessageSpecifierTypeMismatchRuleId = "silentscan/correctness/formatmessage-specifier-type";
    public const string ControlFlowRiskUtf8ColumnComparedWithCodePageLiteralRuleId = "silentscan/correctness/utf8-column-code-page-literal";
    public const string ControlFlowRiskTertiaryWeightsAlwaysNullRuleId = "silentscan/correctness/tertiary-weights-null";
    public const string ControlFlowRiskRepeatedNextValueInOneRowRuleId = "silentscan/correctness/repeated-next-value-for";
    public const string ControlFlowRiskDistinctAggregatesReadInputTwiceRuleId = "silentscan/performance/multiple-distinct-aggregates";
    public const string ControlFlowRiskRepeatedScalarSubqueryRuleId = "silentscan/performance/repeated-scalar-subquery";
    public const string ControlFlowRiskFormatMessageSystemNumberIsNullRuleId = "silentscan/correctness/formatmessage-system-number";
    public const string ControlFlowRiskGeographyBufferIgnoredRuleId = "silentscan/correctness/geography-buffer-ignored";
    public const string ControlFlowRiskFractionTruncatedByIntegerArgumentRuleId = "silentscan/write-loss/fraction-dropped-by-integer-argument";
    public const string ControlFlowRiskGenerateSeriesEstimatesFiftyRowsRuleId = "silentscan/performance/generate-series-fixed-estimate";
    public const string ControlFlowRiskAggregateNotPushedIntoColumnstoreScanRuleId = "silentscan/performance/columnstore-aggregate-not-pushed";
    public const string ControlFlowRiskFormatMessageCutsLongFormatRuleId = "silentscan/write-loss/formatmessage-long-format";
    public const string ControlFlowRiskToDateTimeOffsetRelabelsRuleId = "silentscan/write-loss/todatetimeoffset-relabels-offset";
    public const string ControlFlowRiskEmptyStringComparedAsZeroRuleId = "silentscan/correctness/empty-string-compared-with-number-or-date";
    public const string ControlFlowRiskHashOfNarrowAndUnicodeTextComparedRuleId = "silentscan/correctness/hash-of-varchar-compared-with-nvarchar";
    public const string ControlFlowRiskRandSameForEveryRowRuleId = "silentscan/correctness/rand-same-for-every-row";
    public const string ControlFlowRiskTrailingSpaceSeparatorCutByLenRuleId = "silentscan/correctness/trailing-space-separator-cut-by-len";
    public const string ControlFlowRiskIntegerQuotientComparedWithFractionRuleId = "silentscan/correctness/integer-quotient-compared-with-fraction";
    public const string ControlFlowRiskFormatReturnsNullRuleId = "silentscan/correctness/format-returns-null";
    public const string ControlFlowRiskHexTextTruncatedRuleId = "silentscan/write-loss/hex-text-truncated";
    public const string ControlFlowRiskOpaqueBytesCastToTextRuleId = "silentscan/correctness/opaque-bytes-cast-to-text";
    public const string ControlFlowRiskScopeIdentityAfterInsertWithoutIdentityRuleId = "silentscan/correctness/scope-identity-after-insert-without-identity";
    public const string ControlFlowRiskMoneyMultiplicationRoundedRuleId = "silentscan/write-loss/money-multiplication-precision-loss";
    public const string ControlFlowRiskStringBuiltinNullForLiteralRuleId = "silentscan/correctness/string-function-null-for-literal-argument";
    public const string ControlFlowRiskRandSequentialSeedRuleId = "silentscan/correctness/rand-seeded-by-row-value";
    public const string ControlFlowRiskHashBytesUnknownAlgorithmRuleId = "silentscan/correctness/hashbytes-unknown-algorithm";
    public const string ControlFlowRiskUnistrOutOfRangeCodePointRuleId = "silentscan/string-builtin/unistr-out-of-range-codepoint";
    public const string ControlFlowRiskProcOutputKeywordOmittedRuleId = "silentscan/correctness/proc-output-keyword-omitted";
    public const string ControlFlowRiskColumnsUpdatedByteOrderRuleId = "silentscan/correctness/columns-updated-byte-order";
    public const string ControlFlowRiskCryptoFunctionNullOverwritesColumnRuleId = "silentscan/write-loss/crypto-null-overwrites-column";
    public const string ControlFlowRiskEomonthNullMonthAsZeroRuleId = "silentscan/correctness/eomonth-null-month-as-zero";
    public const string ControlFlowRiskDecompressEmptyBinaryNoErrorRuleId = "silentscan/correctness/decompress-empty-binary-no-error";
    public const string ControlFlowRiskSetBitInvalidValueRuleId = "silentscan/correctness/set-bit-invalid-value";
    public const string ControlFlowRiskStuffNullReplacementDeletesCharsRuleId = "silentscan/correctness/stuff-null-replacement-deletes";
    public const string ControlFlowRiskRoundNullFunctionIgnoredRuleId = "silentscan/correctness/round-null-function-ignored";
    public const string ControlFlowRiskMoneyLiteralRoundingRuleId = "silentscan/write-loss/money-literal-rounding";
    public const string ControlFlowRiskDateTimeFromPartsMsRoundingRuleId = "silentscan/write-loss/datetimefromparts-ms-rounding";
    public const string ControlFlowRiskTryParseIntAcceptsZeroFractionRuleId = "silentscan/correctness/try-parse-int-zero-fraction";
    public const string ControlFlowRiskStrOutOfRangeReturnsNullRuleId = "silentscan/correctness/str-out-of-range-returns-null";
    public const string ControlFlowRiskBase64EncodeNullUrlSafeRuleId = "silentscan/correctness/base64-encode-null-url-safe";
    public const string ControlFlowRiskRegexpInstrNullOptionRuleId = "silentscan/correctness/regexp-instr-null-option";
    public const string ControlFlowRiskDateBucketFractionalWidthRuleId = "silentscan/correctness/date-bucket-fractional-width";
    public const string ControlFlowRiskRoundFractionalFunctionRuleId = "silentscan/correctness/round-fractional-function";
    public const string ControlFlowRiskPatindexNullTextReturnsZeroRuleId = "silentscan/correctness/patindex-null-text-returns-zero";
    public const string ControlFlowRiskJsonModifyNativeNullPathRuleId = "silentscan/correctness/json-modify-native-null-path";
    public const string ControlFlowRiskStringAggNullSeparatorRuleId = "silentscan/correctness/string-agg-null-separator";
    public const string ControlFlowRiskNcharLoneSurrogateRuleId = "silentscan/correctness/nchar-lone-surrogate";
    public const string ControlFlowRiskRegexpReplaceEmptyPatternRuleId = "silentscan/correctness/regexp-replace-empty-pattern";
    public const string ControlFlowRiskRegexpLikeUnicodePatternOnVarCharRuleId = "silentscan/correctness/regexp-like-unicode-pattern-on-varchar";
    public const string ControlFlowRiskStrNullDecimalAsZeroRuleId = "silentscan/correctness/str-null-decimal-as-zero";
    public const string ControlFlowRiskFormatMessageNullArgAsTextRuleId = "silentscan/correctness/formatmessage-null-arg-as-text";
    public const string ControlFlowRiskUnicodeSurrogateSplitRuleId = "silentscan/correctness/unicode-surrogate-split";
    public const string ControlFlowRiskQuotenameInvalidQuoteReturnsNullRuleId = "silentscan/correctness/quotename-invalid-quote-returns-null";
    public const string ControlFlowRiskChangeTrackingMaskNullArgsRuleId = "silentscan/correctness/change-tracking-mask-null-args";
    public const string ControlFlowRiskVerifySignedNullReturnsZeroRuleId = "silentscan/correctness/verifysigned-null-returns-zero";
    public const string ControlFlowRiskTextvalidNullReturnsZeroRuleId = "silentscan/correctness/textvalid-null-returns-zero";
    public const string ControlFlowRiskTryParseFloatRejectsThousandsRuleId = "silentscan/correctness/try-parse-float-rejects-thousands";
    public const string ControlFlowRiskTryParseTimeOnlyDefaultsTodayRuleId = "silentscan/correctness/try-parse-time-defaults-today";
    public const string ControlFlowRiskForXmlMissingTypeRuleId = "silentscan/correctness/for-xml-missing-type";
    public const string ControlFlowRiskReverseSplitsSurrogatesRuleId = "silentscan/correctness/reverse-splits-surrogates";
    public const string ControlFlowRiskRaiserrorLowSeverityLeavesErrorZeroRuleId = "silentscan/correctness/raiserror-low-severity-error-zero";
    public const string NonUniqueUpdateSourceRuleId = "silentscan/correctness/nonunique-update-source";
    public const string CheckConstraintPredicateContradictionIntervalRuleId = "silentscan/correctness/check-constraint-predicate-contradiction";
    public const string NotNullPredicateContradictionRuleId = "silentscan/correctness/not-null-predicate-contradiction";
    public const string ForcedSerialTableVariableModificationRuleId = "silentscan/forced-serial/table-variable-modification";
    public const string ForcedSerialOutputReturnedToClientRuleId = "silentscan/forced-serial/output-returned-to-client";
    public const string ForcedSerialUpdatingWritebackVariableRuleId = "silentscan/forced-serial/updating-writeback-variable";
    public const string ForcedSerialInsertBelowParallelInsertLevelRuleId = "silentscan/forced-serial/insert-below-parallel-insert-level";
    public const string ForcedSerialTablockInsertBlockedRuleId = "silentscan/forced-serial/tablock-insert-blocked";
    public const string ForcedSerialRowCountLimitForcesSerialInsertRuleId = "silentscan/forced-serial/set-rowcount-insert";
    public const string ForcedSerialTooManyColumnsForExchangeRuleId = "silentscan/forced-serial/too-many-columns-for-exchange";
    public const string ForcedSerialMemoryOptimizedModificationRuleId = "silentscan/forced-serial/memory-optimized-modification";
    public const string ForcedSerialSelfReferencingLobModificationRuleId = "silentscan/forced-serial/self-referencing-lob-modification";
    public const string ForcedSerialJsonIndexUpdateRuleId = "silentscan/forced-serial/json-index-update";

    public const string ForcedSerialClrTableFunctionDataAccessRuleId = "silentscan/forced-serial/clr-table-function-data-access";

    public const string ForcedSerialMemoryOptimizedReadBelowParallelLevelRuleId = "silentscan/forced-serial/memory-optimized-read-below-compat-130";
    public const string ForcedSerialIdentityIntoSerialInsertRuleId = "silentscan/forced-serial/identity-into-serial-insert";
    public const string ForcedSerialFastForwardCursorRuleId ="silentscan/forced-serial/fast-forward-cursor";
    public const string ForcedSerialDynamicCursorRuleId = "silentscan/forced-serial/dynamic-cursor";
    public const string ForcedSerialNonParallelizableIntrinsicRuleId = "silentscan/forced-serial/nonparallelizable-intrinsic";
    public const string UntrustedCheckConstraintRuleId = "silentscan/catalog/untrusted-check-constraint";
    public const string UntrustedForeignKeyRuleId = "silentscan/catalog/untrusted-foreign-key";
    public const string MultiReferencedCteRuleId = "silentscan/lineage/multi-referenced-cte";
    public const string PartialCompositeForeignKeyJoinRuleId = "silentscan/join/partial-composite-fk";
    public const string OuterJoinPredicateCollapseRuleId = "silentscan/join/outer-join-predicate-collapse";
    public const string OrAcrossColumnsWithOuterReferenceRuleId = "silentscan/join/or-across-columns-with-outer-reference";
    public const string WindowPartitionVariableBelowCompat160RuleId = "silentscan/predicates/window-partition-variable-below-compat-160";
    public const string ConcatenatedValueInConstantSqlRuleId = "silentscan/dynamic-sql/concatenated-value-in-constant-sql";
    public const string ExecStringConcatenatesParameterizableValueRuleId = "silentscan/dynamic-sql/exec-string-concatenates-parameterizable-value";
    public const string TempTableExecShapeColumnTypeMismatchRuleId = "silentscan/dynamic-sql/insert-exec-temp-table-column-type-mismatch";
    public const string ExecResultSetsShapeColumnTypeMismatchRuleId = "silentscan/dynamic-sql/exec-with-result-sets-column-type-mismatch";
    public const string SelfReferencingDmlRuleId = "silentscan/dml/self-referencing";
    public const string TemporalTableHistoryIndexGapRuleId = "silentscan/catalog/temporal-history-index-gap";
    public const string CheckConstraintNullNotHandledRuleId = "silentscan/catalog/check-constraint-null-not-handled";
    public const string StaleSelectStarViewRuleId = "silentscan/catalog/stale-select-star-view";
    public const string BareTopNoOrderByRuleId = "silentscan/query/bare-top-no-order-by";
    public const string VariableAccumulationOrderByExpressionRuleId = "silentscan/query/variable-accumulation-order-by-expression";
    public const string OrderByCollationTertiaryKeyRuleId = "silentscan/query/order-by-collation-tertiary-key";
    public const string StringAggMissingOrderRuleId = "silentscan/string-builtin/string-agg-missing-order";
    public const string ForXmlPathMissingOrderRuleId = "silentscan/query/for-xml-path-missing-order";
    public const string ForXmlAutoMissingOrderRuleId = "silentscan/query/for-xml-auto-missing-order";
    public const string ModuleIgnoredSetOptionRuleId = "silentscan/query/module-ignored-set-option";
    public const string JsonArrayAggMissingOrderRuleId = "silentscan/json-builtin/json-arrayagg-missing-order";
    public const string JsonObjectDuplicateKeyRuleId = "silentscan/json-builtin/json-object-duplicate-key";
    public const string JsonPathCaseCollisionRuleId = "silentscan/json-builtin/json-path-case-collision";
    public const string JsonObjectKeyNotSupportedRuleId = "silentscan/json-builtin/json-object-key-not-supported";
    public const string JsonReturningFloatRoundedRuleId = "silentscan/json-builtin/returning-json-float-rounded";
    public const string EditDistanceCappedComparisonRuleId = "silentscan/string-builtin/edit-distance-capped-comparison";
    public const string EditDistanceMultiByteVarcharRuleId = "silentscan/string-builtin/edit-distance-multi-byte-varchar";
    public const string UnistrUnpairedSurrogateRuleId = "silentscan/string-builtin/unistr-unpaired-surrogate";
    public const string RegexpReplaceDollarBackreferenceRuleId = "silentscan/string-builtin/regexp-replace-dollar-backreference";
    public const string RegexpReplaceMissingGroupRuleId = "silentscan/string-builtin/regexp-replace-missing-group";

    public static string RegexpReplaceBackreferenceRuleId(RegexpReplaceBackreferenceFindingKind kind) =>
        kind == RegexpReplaceBackreferenceFindingKind.DollarToken ? RegexpReplaceDollarBackreferenceRuleId : RegexpReplaceMissingGroupRuleId;
    public const string RegexpDefaultCaseSensitiveOnCiColumnRuleId = "silentscan/string-builtin/regexp-default-case-sensitive-on-ci-collation";
    public const string WeightlessLiteralRuleId = "silentscan/correctness/weightless-literal-matches-empty-string";
    public const string RegexpAccentInsensitiveColumnRuleId = "silentscan/string-builtin/regexp-accent-insensitive-column-unsupported";
    public const string StringConcatNullRuleId = "silentscan/predicate/plus-operator-null-propagation";
    public const string SecurityPredicateIndexRuleId = "silentscan/catalog/rls-predicate-unindexed-column";
    public const string WindowFrameImplicitDefaultRangeFrameRuleId = "silentscan/window-frame/implicit-default-range";
    public const string WindowFrameExplicitRangeFrameRuleId = "silentscan/window-frame/explicit-range";
    public const string WindowFrameLargeRowsFrameRuleId = "silentscan/window-frame/large-rows";
    public static string WindowFrameRuleId(WindowFrameFindingKind kind) => kind switch
    {
        WindowFrameFindingKind.ImplicitDefaultRangeFrame => WindowFrameImplicitDefaultRangeFrameRuleId,
        WindowFrameFindingKind.ExplicitRangeFrame => WindowFrameExplicitRangeFrameRuleId,
        WindowFrameFindingKind.LargeRowsFrame => WindowFrameLargeRowsFrameRuleId,
        _ => throw new ArgumentOutOfRangeException(nameof(kind), kind, null),
    };
    public const string BoundedStringBuiltinTruncationReplicateResultTruncatedRuleId = "silentscan/string-builtin/replicate-truncated";
    public const string BoundedStringBuiltinTruncationReplaceResultTruncatedRuleId = "silentscan/string-builtin/replace-truncated";
    public const string BoundedStringBuiltinTruncationSpaceResultTruncatedRuleId = "silentscan/string-builtin/space-truncated";
    public const string BoundedStringBuiltinTruncationStuffResultTruncatedRuleId = "silentscan/string-builtin/stuff-truncated";
    public static string BoundedStringBuiltinTruncationRuleId(BoundedStringBuiltinTruncationFindingKind kind) => kind switch
    {
        BoundedStringBuiltinTruncationFindingKind.ReplicateResultTruncated => BoundedStringBuiltinTruncationReplicateResultTruncatedRuleId,
        BoundedStringBuiltinTruncationFindingKind.ReplaceResultTruncated => BoundedStringBuiltinTruncationReplaceResultTruncatedRuleId,
        BoundedStringBuiltinTruncationFindingKind.SpaceResultTruncated => BoundedStringBuiltinTruncationSpaceResultTruncatedRuleId,
        BoundedStringBuiltinTruncationFindingKind.StuffResultTruncated => BoundedStringBuiltinTruncationStuffResultTruncatedRuleId,
        _ => throw new ArgumentOutOfRangeException(nameof(kind), kind, null),
    };
    public const string TransactionHygieneImplicitTransactionUnresolvedOnSomePathRuleId = "silentscan/control-flow/unresolved-implicit-transaction";
    public static string TransactionHygieneRuleId(TransactionHygieneFindingKind kind) => kind switch
    {
        TransactionHygieneFindingKind.ImplicitTransactionUnresolvedOnSomePath => TransactionHygieneImplicitTransactionUnresolvedOnSomePathRuleId,
        _ => throw new ArgumentOutOfRangeException(nameof(kind), kind, null),
    };
    public const string OutputParameterRuleId = "silentscan/control-flow/unassigned-output-parameter";
    public const string CompositeIndexLeadingColumnRuleId = "silentscan/index-shape/composite-leading-column-unconstrained";
    public const string HashIndexKeyPartlyBoundRuleId = "silentscan/index-shape/hash-index-key-partly-bound";
    public const string LaterKeyPredicatesResidualRuleId = "silentscan/index-shape/later-key-predicates-residual";
    public const string MissingStatisticsRuleId = "silentscan/statistics/no-applicable-statistic-auto-create-disabled";
    public const string IndexHintHintedIndexNotSeekableRuleId = "silentscan/hint/index-not-seekable";
    public static string IndexHintRuleId(IndexHintFindingKind kind) => kind switch
    {
        IndexHintFindingKind.HintedIndexNotSeekable => IndexHintHintedIndexNotSeekableRuleId,
        _ => throw new ArgumentOutOfRangeException(nameof(kind), kind, null),
    };
    public const string DateFirstDependentWeekFunctionRuleId = "silentscan/session-date/datefirst-dependent-week-function";
    public const string AmbiguousDateLiteralConversionRuleId = "silentscan/session-date/ambiguous-date-literal-conversion";
    public const string CartesianJoinCommaJoinRuleId = "silentscan/join/cartesian-comma-join";
    public const string CartesianJoinExplicitCrossJoinRuleId = "silentscan/join/cartesian-cross-join";
    public const string CartesianJoinAlwaysFalseInnerJoinPredicateRuleId = "silentscan/join/always-false-inner-join-predicate";
    public const string CartesianJoinJoinPredicateEmptyWithWhereClauseRuleId = "silentscan/join/join-predicate-empty-with-where-clause";
    public const string CartesianJoinNullTestArmRuleId = "silentscan/join/null-test-arm-leaves-no-join-key";
    public static string CartesianJoinRuleId(CartesianJoinKind kind) => kind switch
    {
        CartesianJoinKind.CommaJoin => CartesianJoinCommaJoinRuleId,
        CartesianJoinKind.ExplicitCrossJoin => CartesianJoinExplicitCrossJoinRuleId,
        CartesianJoinKind.AlwaysFalseInnerJoinPredicate => CartesianJoinAlwaysFalseInnerJoinPredicateRuleId,
        CartesianJoinKind.JoinPredicateEmptyWithWhereClause => CartesianJoinJoinPredicateEmptyWithWhereClauseRuleId,
        CartesianJoinKind.NullTestArmLeavesNoJoinKey => CartesianJoinNullTestArmRuleId,
        _ => throw new ArgumentOutOfRangeException(nameof(kind), kind, null),
    };

    public const string TruncateSwallowedRuleId = "silentscan/control-flow/truncate-swallowed-by-catch";
    public const string DatabaseConfigurationAutoCloseOnRuleId = "silentscan/database/auto-close-on";
    public const string DatabaseConfigurationAutoCreateStatisticsOffRuleId = "silentscan/database/auto-create-statistics-off";
    public const string DatabaseConfigurationAutoUpdateStatisticsOffRuleId = "silentscan/database/auto-update-statistics-off";
    public const string DatabaseConfigurationSpatialPersistedComputedColumnDisabledOnCompatibilityLevelChangeRuleId = "silentscan/database/spatial-persisted-computed-column-compatibility-change";
    public static string DatabaseConfigurationRuleId(DatabaseConfigurationFindingKind kind) => kind switch
    {
        DatabaseConfigurationFindingKind.AutoCloseOn => DatabaseConfigurationAutoCloseOnRuleId,
        DatabaseConfigurationFindingKind.AutoCreateStatisticsOff => DatabaseConfigurationAutoCreateStatisticsOffRuleId,
        DatabaseConfigurationFindingKind.AutoUpdateStatisticsOff => DatabaseConfigurationAutoUpdateStatisticsOffRuleId,
        DatabaseConfigurationFindingKind.SpatialPersistedComputedColumnDisabledOnCompatibilityLevelChange => DatabaseConfigurationSpatialPersistedComputedColumnDisabledOnCompatibilityLevelChangeRuleId,
        _ => throw new ArgumentOutOfRangeException(nameof(kind), kind, null),
    };
    public const string UnindexedTempTableUsageJoinOperandRuleId = "silentscan/temp-table/unindexed-join-operand";
    public const string UnindexedTempTableUsageFilteredInWhereRuleId = "silentscan/temp-table/unindexed-where-filter";
    public static string UnindexedTempTableUsageRuleId(UnindexedTempTableUsageKind kind) => kind switch
    {
        UnindexedTempTableUsageKind.JoinOperand => UnindexedTempTableUsageJoinOperandRuleId,
        UnindexedTempTableUsageKind.FilteredInWhere => UnindexedTempTableUsageFilteredInWhereRuleId,
        _ => throw new ArgumentOutOfRangeException(nameof(kind), kind, null),
    };
    public const string ViewOrderingTopPercentOrderByNeverLimitsRuleId = "silentscan/view/top-percent-order-by-no-op";
    public const string ViewOrderingOrderByNotGuaranteedToConsumerRuleId = "silentscan/view/order-by-not-guaranteed";
    public static string ViewOrderingRuleId(ViewOrderingFindingKind kind) => kind switch
    {
        ViewOrderingFindingKind.TopPercentOrderByNeverLimits => ViewOrderingTopPercentOrderByNeverLimitsRuleId,
        ViewOrderingFindingKind.OrderByNotGuaranteedToConsumer => ViewOrderingOrderByNotGuaranteedToConsumerRuleId,
        _ => throw new ArgumentOutOfRangeException(nameof(kind), kind, null),
    };
    public const string IndexDesignHeapWithNonclusteredIndexesRuleId = "silentscan/index-design/heap-with-nonclustered-indexes";
    public const string IndexDesignRandomClusteredKeyGuidDefaultRuleId = "silentscan/index-design/random-clustered-key-guid-default";
    public const string IndexDesignDuplicateIndexRuleId = "silentscan/index-design/duplicate-index";
    public const string IndexDesignSubsumedIndexRuleId = "silentscan/index-design/subsumed-index";
    public const string IndexDesignUnindexedForeignKeyRuleId = "silentscan/index-design/unindexed-foreign-key";
    public const string IndexDesignFilterColumnNotInIndexRuleId = "silentscan/index-design/filter-column-not-in-index";
    public const string IndexDesignNoRecomputeStatisticsRuleId = "silentscan/index-design/no-recompute-statistics";
    public const string IndexDesignRowOrPageLockingDisabledRuleId = "silentscan/index-design/row-or-page-locking-disabled";
    public static string IndexDesignRuleId(IndexDesignFindingKind kind) => kind switch
    {
        IndexDesignFindingKind.HeapWithNonclusteredIndexes => IndexDesignHeapWithNonclusteredIndexesRuleId,
        IndexDesignFindingKind.RandomClusteredKeyGuidDefault => IndexDesignRandomClusteredKeyGuidDefaultRuleId,
        IndexDesignFindingKind.DuplicateIndex => IndexDesignDuplicateIndexRuleId,
        IndexDesignFindingKind.SubsumedIndex => IndexDesignSubsumedIndexRuleId,
        IndexDesignFindingKind.UnindexedForeignKey => IndexDesignUnindexedForeignKeyRuleId,
        IndexDesignFindingKind.FilterColumnNotInIndex => IndexDesignFilterColumnNotInIndexRuleId,
        IndexDesignFindingKind.NoRecomputeStatistics => IndexDesignNoRecomputeStatisticsRuleId,
        IndexDesignFindingKind.RowOrPageLockingDisabled => IndexDesignRowOrPageLockingDisabledRuleId,
        _ => throw new ArgumentOutOfRangeException(nameof(kind), kind, null),
    };
    public const string ForcedParameterizationLikePatternLiteralRuleId = "silentscan/forced-parameterization/like-pattern-literal";
    public const string ForcedParameterizationJsonValuePathLiteralRuleId = "silentscan/forced-parameterization/json-value-path-literal";
    public const string ForcedParameterizationTopOrPagingLiteralRuleId = "silentscan/forced-parameterization/top-or-paging-literal";
    public const string ForcedParameterizationSelectListLiteralRuleId = "silentscan/forced-parameterization/select-list-literal";
    public const string ForcedParameterizationHavingLiteralRuleId = "silentscan/forced-parameterization/having-literal";
    public const string ForcedParameterizationOrderByExpressionLiteralRuleId = "silentscan/forced-parameterization/order-by-expression-literal";
    public const string ForcedParameterizationTableSampleSizeLiteralRuleId = "silentscan/forced-parameterization/table-sample-size-literal";
    public const string ForcedParameterizationDmlOutputListLiteralRuleId = "silentscan/forced-parameterization/dml-output-list-literal";
    public const string ForcedParameterizationUnionHintLiteralRuleId = "silentscan/forced-parameterization/union-hint-literal";
    public const string ForcedParameterizationConvertStyleCodeLiteralRuleId = "silentscan/forced-parameterization/convert-style-code-literal";
    public const string ForcedParameterizationGroupByExpressionLiteralRuleId = "silentscan/forced-parameterization/group-by-expression-literal";
    public const string ForcedParameterizationArithmeticOperandLiteralRuleId = "silentscan/forced-parameterization/arithmetic-operand-literal";
    public const string ForcedParameterizationTsEqualArgumentLiteralRuleId = "silentscan/forced-parameterization/tsequal-argument-literal";
    public const string ForcedParameterizationDoubleColonFunctionArgumentLiteralRuleId = "silentscan/forced-parameterization/double-colon-function-argument-literal";
    public const string ForcedParameterizationOdbcEscapeLiteralRuleId = "silentscan/forced-parameterization/odbc-escape-literal";
    public static string ForcedParameterizationRuleId(ForcedParameterizationFindingKind kind) => kind switch
    {
        ForcedParameterizationFindingKind.ArithmeticOperandLiteral => ForcedParameterizationArithmeticOperandLiteralRuleId,
        ForcedParameterizationFindingKind.TsEqualArgumentLiteral => ForcedParameterizationTsEqualArgumentLiteralRuleId,
        ForcedParameterizationFindingKind.DoubleColonFunctionArgumentLiteral => ForcedParameterizationDoubleColonFunctionArgumentLiteralRuleId,
        ForcedParameterizationFindingKind.LikePatternLiteral => ForcedParameterizationLikePatternLiteralRuleId,
        ForcedParameterizationFindingKind.JsonValuePathLiteral => ForcedParameterizationJsonValuePathLiteralRuleId,
        ForcedParameterizationFindingKind.TopOrPagingLiteral => ForcedParameterizationTopOrPagingLiteralRuleId,
        ForcedParameterizationFindingKind.SelectListLiteral => ForcedParameterizationSelectListLiteralRuleId,
        ForcedParameterizationFindingKind.HavingLiteral => ForcedParameterizationHavingLiteralRuleId,
        ForcedParameterizationFindingKind.OrderByExpressionLiteral => ForcedParameterizationOrderByExpressionLiteralRuleId,
        ForcedParameterizationFindingKind.TableSampleSizeLiteral => ForcedParameterizationTableSampleSizeLiteralRuleId,
        ForcedParameterizationFindingKind.DmlOutputListLiteral => ForcedParameterizationDmlOutputListLiteralRuleId,
        ForcedParameterizationFindingKind.UnionHintLiteral => ForcedParameterizationUnionHintLiteralRuleId,
        ForcedParameterizationFindingKind.ConvertStyleCodeLiteral => ForcedParameterizationConvertStyleCodeLiteralRuleId,
        ForcedParameterizationFindingKind.OdbcEscapeLiteral => ForcedParameterizationOdbcEscapeLiteralRuleId,
        ForcedParameterizationFindingKind.GroupByExpressionLiteral => ForcedParameterizationGroupByExpressionLiteralRuleId,
        _ => throw new ArgumentOutOfRangeException(nameof(kind), kind, null),
    };
    public const string SetOptionQuotedIdentifierOffBlocksIndexedFeatureRuleId = "silentscan/set-option/quoted-identifier-off";
    public const string SetOptionNumericRoundabortOnBlocksIndexedFeatureRuleId = "silentscan/set-option/numeric-roundabort-on";
    public const string SetOptionAnsiNullsOffBlocksIndexedFeatureRuleId = "silentscan/set-option/ansi-nulls-off";
    public const string SetOptionAnsiWarningsOffBlocksIndexedFeatureRuleId = "silentscan/set-option/ansi-warnings-off";
    public const string SetOptionConcatNullYieldsNullOffBlocksIndexedFeatureRuleId = "silentscan/set-option/concat-null-yields-null-off";
    public const string SetOptionAnsiPaddingOffBlocksIndexedFeatureRuleId = "silentscan/set-option/ansi-padding-off";
    public static string SetOptionRuleId(SetOptionFindingKind kind) => kind switch
    {
        SetOptionFindingKind.QuotedIdentifierOffBlocksIndexedFeature => SetOptionQuotedIdentifierOffBlocksIndexedFeatureRuleId,
        SetOptionFindingKind.NumericRoundabortOnBlocksIndexedFeature => SetOptionNumericRoundabortOnBlocksIndexedFeatureRuleId,
        SetOptionFindingKind.AnsiNullsOffBlocksIndexedFeature => SetOptionAnsiNullsOffBlocksIndexedFeatureRuleId,
        SetOptionFindingKind.AnsiWarningsOffBlocksIndexedFeature => SetOptionAnsiWarningsOffBlocksIndexedFeatureRuleId,
        SetOptionFindingKind.ConcatNullYieldsNullOffBlocksIndexedFeature => SetOptionConcatNullYieldsNullOffBlocksIndexedFeatureRuleId,
        SetOptionFindingKind.AnsiPaddingOffBlocksIndexedFeature => SetOptionAnsiPaddingOffBlocksIndexedFeatureRuleId,
        _ => throw new ArgumentOutOfRangeException(nameof(kind), kind, "Unhandled SetOptionFindingKind."),
    };
    public static string UnparameterizedDynamicSqlRuleId(UnparameterizedDynamicSqlFindingKind kind) => kind switch
    {
        UnparameterizedDynamicSqlFindingKind.ConcatenatedValueInConstantSql => ConcatenatedValueInConstantSqlRuleId,
        UnparameterizedDynamicSqlFindingKind.ExecStringConcatenatesParameterizableValue => ExecStringConcatenatesParameterizableValueRuleId,
        _ => throw new ArgumentOutOfRangeException(nameof(kind), kind, "Unhandled UnparameterizedDynamicSqlFindingKind."),
    };
    public static string TempTableExecShapeRuleId(TempTableExecShapeFindingKind kind) => kind switch
    {
        TempTableExecShapeFindingKind.ColumnTypeMismatch => TempTableExecShapeColumnTypeMismatchRuleId,
        _ => throw new ArgumentOutOfRangeException(nameof(kind), kind, "Unhandled TempTableExecShapeFindingKind."),
    };
    public static string ExecResultSetsShapeRuleId(ExecResultSetsShapeFindingKind kind) => kind switch
    {
        ExecResultSetsShapeFindingKind.ColumnTypeMismatch => ExecResultSetsShapeColumnTypeMismatchRuleId,
        _ => throw new ArgumentOutOfRangeException(nameof(kind), kind, "Unhandled ExecResultSetsShapeFindingKind."),
    };
    public static string ForcedSerialRuleId(ForcedSerialFindingKind kind) => kind switch
    {
        ForcedSerialFindingKind.TableVariableModification => ForcedSerialTableVariableModificationRuleId,
        ForcedSerialFindingKind.FastForwardCursor => ForcedSerialFastForwardCursorRuleId,
        ForcedSerialFindingKind.DynamicCursor => ForcedSerialDynamicCursorRuleId,
        ForcedSerialFindingKind.NonParallelizableIntrinsic => ForcedSerialNonParallelizableIntrinsicRuleId,
        ForcedSerialFindingKind.OutputReturnedToClient => ForcedSerialOutputReturnedToClientRuleId,
        ForcedSerialFindingKind.UpdatingWritebackVariable => ForcedSerialUpdatingWritebackVariableRuleId,
        ForcedSerialFindingKind.InsertBelowParallelInsertLevel => ForcedSerialInsertBelowParallelInsertLevelRuleId,
        ForcedSerialFindingKind.TablockInsertBlocked => ForcedSerialTablockInsertBlockedRuleId,
        ForcedSerialFindingKind.RowCountLimitForcesSerialInsert => ForcedSerialRowCountLimitForcesSerialInsertRuleId,
        ForcedSerialFindingKind.TooManyColumnsForExchange => ForcedSerialTooManyColumnsForExchangeRuleId,
        ForcedSerialFindingKind.MemoryOptimizedModification => ForcedSerialMemoryOptimizedModificationRuleId,
        ForcedSerialFindingKind.SelfReferencingLobModification => ForcedSerialSelfReferencingLobModificationRuleId,
        ForcedSerialFindingKind.JsonIndexUpdate => ForcedSerialJsonIndexUpdateRuleId,
        ForcedSerialFindingKind.ClrTableFunctionDataAccess => ForcedSerialClrTableFunctionDataAccessRuleId,
        ForcedSerialFindingKind.MemoryOptimizedReadBelowParallelLevel => ForcedSerialMemoryOptimizedReadBelowParallelLevelRuleId,
        ForcedSerialFindingKind.IdentityIntoSerialInsert => ForcedSerialIdentityIntoSerialInsertRuleId,
        _ => throw new ArgumentOutOfRangeException(nameof(kind), kind, "Unhandled ForcedSerialFindingKind."),
    };
    public static string DeprecatedSyntaxRuleId(DeprecatedSyntaxFindingKind kind) => kind switch
    {
        DeprecatedSyntaxFindingKind.EqualsNullComparison => DeprecatedSyntaxEqualsNullComparisonRuleId,
        DeprecatedSyntaxFindingKind.NotEqualsNullComparison => DeprecatedSyntaxNotEqualsNullComparisonRuleId,
        _ => throw new ArgumentOutOfRangeException(nameof(kind), kind, "Unhandled DeprecatedSyntaxFindingKind."),
    };
    public static string ControlFlowRiskRuleId(ControlFlowRiskFindingKind kind) => kind switch
    {
        ControlFlowRiskFindingKind.DirtyReadIsolationHint => ControlFlowRiskDirtyReadIsolationHintRuleId,
        ControlFlowRiskFindingKind.ReadCommittedLockRevertsRowVersioning => ControlFlowRiskReadCommittedLockRevertsRowVersioningRuleId,
        ControlFlowRiskFindingKind.LegacyIdentityIntrinsic => ControlFlowRiskLegacyIdentityIntrinsicRuleId,
        ControlFlowRiskFindingKind.CaseExpressionMissingElse => ControlFlowRiskCaseExpressionMissingElseRuleId,
        ControlFlowRiskFindingKind.NonDeterministicCaseInput => ControlFlowRiskNonDeterministicCaseInputRuleId,
        ControlFlowRiskFindingKind.GlobalReadAfterResettingStatement => ControlFlowRiskGlobalReadAfterResettingStatementRuleId,
        ControlFlowRiskFindingKind.SubqueryColumnBindsToOuterQuery => ControlFlowRiskSubqueryColumnBindsToOuterQueryRuleId,
        ControlFlowRiskFindingKind.LagLeadDefaultConverted => ControlFlowRiskLagLeadDefaultConvertedRuleId,
        ControlFlowRiskFindingKind.DateTimeFloorByIntegerCast => ControlFlowRiskDateTimeFloorByIntegerCastRuleId,
        ControlFlowRiskFindingKind.ChooseNondeterministicIndex => ControlFlowRiskChooseNondeterministicIndexRuleId,
        ControlFlowRiskFindingKind.DynamicSetHasNoEffect => ControlFlowRiskDynamicSetHasNoEffectRuleId,
        ControlFlowRiskFindingKind.IntegerRadiansDegrees => ControlFlowRiskIntegerRadiansDegreesRuleId,
        ControlFlowRiskFindingKind.CaseChangeUtf8ExpansionEmpties => ControlFlowRiskCaseChangeUtf8ExpansionEmptiesRuleId,
        ControlFlowRiskFindingKind.UnsizedCastCutsText => ControlFlowRiskUnsizedCastCutsTextRuleId,
        ControlFlowRiskFindingKind.UnsizedDecimalDropsFraction => ControlFlowRiskUnsizedDecimalDropsFractionRuleId,
        ControlFlowRiskFindingKind.UnpivotDropsNullRows => ControlFlowRiskUnpivotDropsNullRowsRuleId,
        ControlFlowRiskFindingKind.SetTextSizeSilentCap => ControlFlowRiskSetTextSizeSilentCapRuleId,
        ControlFlowRiskFindingKind.VectorPropertyUnknownName => ControlFlowRiskVectorPropertyUnknownNameRuleId,
        ControlFlowRiskFindingKind.DateNameLanguageDependent => ControlFlowRiskDateNameLanguageDependentRuleId,
        ControlFlowRiskFindingKind.SetForcePlanFreezesJoinOrder => ControlFlowRiskSetForcePlanFreezesJoinOrderRuleId,
        ControlFlowRiskFindingKind.NonDeterministicOperandCopied => ControlFlowRiskNonDeterministicOperandCopiedRuleId,
        ControlFlowRiskFindingKind.BranchTypeMergeLoss => ControlFlowRiskBranchTypeMergeLossRuleId,
        ControlFlowRiskFindingKind.AggregateDecimalScaleCut => ControlFlowRiskAggregateDecimalScaleCutRuleId,
        ControlFlowRiskFindingKind.OrderByNameBindsToConvertedAlias => ControlFlowRiskOrderByNameBindsToConvertedAliasRuleId,
        ControlFlowRiskFindingKind.SubqueryColumnComparedWithItself => ControlFlowRiskSubqueryColumnComparedWithItselfRuleId,
        ControlFlowRiskFindingKind.IntegerAverageConvertedToFraction => ControlFlowRiskIntegerAverageConvertedToFractionRuleId,
        ControlFlowRiskFindingKind.IntegerDivisionConvertedToFraction => ControlFlowRiskIntegerDivisionConvertedToFractionRuleId,        ControlFlowRiskFindingKind.InsertTopIgnoresOrderBy => ControlFlowRiskInsertTopIgnoresOrderByRuleId,
        ControlFlowRiskFindingKind.ProcedureReturnCoerced => ControlFlowRiskProcedureReturnCoercedRuleId,
        ControlFlowRiskFindingKind.SetRowCountWithoutOrderBy => ControlFlowRiskSetRowCountWithoutOrderByRuleId,
        ControlFlowRiskFindingKind.CursorLoopReadsAnotherFetchStatus => ControlFlowRiskCursorLoopReadsAnotherFetchStatusRuleId,
        ControlFlowRiskFindingKind.BulkInsertSkipsConstraints => ControlFlowRiskBulkInsertSkipsConstraintsRuleId,
        ControlFlowRiskFindingKind.IntegerQuotientRounded => ControlFlowRiskIntegerQuotientRoundedRuleId,
        ControlFlowRiskFindingKind.BulkInsertSkipsTriggers => ControlFlowRiskBulkInsertSkipsTriggersRuleId,
        ControlFlowRiskFindingKind.IsNumericAcceptsNonNumbers => ControlFlowRiskIsNumericAcceptsNonNumbersRuleId,
        ControlFlowRiskFindingKind.ColonFractionReadAsMilliseconds => ControlFlowRiskColonFractionReadAsMillisecondsRuleId,
        ControlFlowRiskFindingKind.DateDiffCountsUtcBoundaries => ControlFlowRiskDateDiffCountsUtcBoundariesRuleId,
        ControlFlowRiskFindingKind.ToDateTimeOffsetRelabels => ControlFlowRiskToDateTimeOffsetRelabelsRuleId,
        ControlFlowRiskFindingKind.EmptyStringComparedAsZero => ControlFlowRiskEmptyStringComparedAsZeroRuleId,
        ControlFlowRiskFindingKind.NoExecSkipsRestOfModule => ControlFlowRiskNoExecSkipsRestOfModuleRuleId,
        ControlFlowRiskFindingKind.ParseShiftsOffsetToHostTime => ControlFlowRiskParseShiftsOffsetToHostTimeRuleId,
        ControlFlowRiskFindingKind.DateBucketOffsetBucketsInUtc => ControlFlowRiskDateBucketOffsetBucketsInUtcRuleId,
        ControlFlowRiskFindingKind.GenerateSeriesAlwaysEmpty => ControlFlowRiskGenerateSeriesAlwaysEmptyRuleId,
        ControlFlowRiskFindingKind.TryParseDecimalOverPrecision => ControlFlowRiskTryParseDecimalOverPrecisionRuleId,
        ControlFlowRiskFindingKind.ChangeTrackingMaskWithoutColumnTracking => ControlFlowRiskChangeTrackingMaskWithoutColumnTrackingRuleId,
        ControlFlowRiskFindingKind.CollateChangesCodePage => ControlFlowRiskCollateChangesCodePageRuleId,
        ControlFlowRiskFindingKind.BackslashNewlineRemoved => ControlFlowRiskBackslashNewlineRemovedRuleId,
        ControlFlowRiskFindingKind.LikeNeverMatchesNumericText => ControlFlowRiskLikeNeverMatchesNumericTextRuleId,
        ControlFlowRiskFindingKind.FormatPrecisionTakenAsCustom => ControlFlowRiskFormatPrecisionTakenAsCustomRuleId,
        ControlFlowRiskFindingKind.FuzzyMatchIgnoresCaseInsensitivity => ControlFlowRiskFuzzyMatchIgnoresCaseInsensitivityRuleId,
        ControlFlowRiskFindingKind.FormatMessageSpecifierTypeMismatch => ControlFlowRiskFormatMessageSpecifierTypeMismatchRuleId,
        ControlFlowRiskFindingKind.Utf8ColumnComparedWithCodePageLiteral => ControlFlowRiskUtf8ColumnComparedWithCodePageLiteralRuleId,
        ControlFlowRiskFindingKind.TertiaryWeightsAlwaysNull => ControlFlowRiskTertiaryWeightsAlwaysNullRuleId,
        ControlFlowRiskFindingKind.RepeatedNextValueInOneRow => ControlFlowRiskRepeatedNextValueInOneRowRuleId,
        ControlFlowRiskFindingKind.DistinctAggregatesReadInputTwice => ControlFlowRiskDistinctAggregatesReadInputTwiceRuleId,
        ControlFlowRiskFindingKind.RepeatedScalarSubquery => ControlFlowRiskRepeatedScalarSubqueryRuleId,
        ControlFlowRiskFindingKind.FormatMessageSystemNumberIsNull => ControlFlowRiskFormatMessageSystemNumberIsNullRuleId,
        ControlFlowRiskFindingKind.GeographyBufferIgnored => ControlFlowRiskGeographyBufferIgnoredRuleId,
        ControlFlowRiskFindingKind.FractionTruncatedByIntegerArgument => ControlFlowRiskFractionTruncatedByIntegerArgumentRuleId,
        ControlFlowRiskFindingKind.GenerateSeriesEstimatesFiftyRows => ControlFlowRiskGenerateSeriesEstimatesFiftyRowsRuleId,
        ControlFlowRiskFindingKind.AggregateNotPushedIntoColumnstoreScan => ControlFlowRiskAggregateNotPushedIntoColumnstoreScanRuleId,
        ControlFlowRiskFindingKind.FormatMessageCutsLongFormat => ControlFlowRiskFormatMessageCutsLongFormatRuleId,
        ControlFlowRiskFindingKind.HashOfNarrowAndUnicodeTextCompared => ControlFlowRiskHashOfNarrowAndUnicodeTextComparedRuleId,
        ControlFlowRiskFindingKind.RandSameForEveryRow => ControlFlowRiskRandSameForEveryRowRuleId,
        ControlFlowRiskFindingKind.TrailingSpaceSeparatorCutByLen => ControlFlowRiskTrailingSpaceSeparatorCutByLenRuleId,
        ControlFlowRiskFindingKind.IntegerQuotientComparedWithFraction => ControlFlowRiskIntegerQuotientComparedWithFractionRuleId,
        ControlFlowRiskFindingKind.FormatReturnsNull => ControlFlowRiskFormatReturnsNullRuleId,
        ControlFlowRiskFindingKind.HexTextTruncated => ControlFlowRiskHexTextTruncatedRuleId,
        ControlFlowRiskFindingKind.OpaqueBytesCastToText => ControlFlowRiskOpaqueBytesCastToTextRuleId,
        ControlFlowRiskFindingKind.ScopeIdentityAfterInsertWithoutIdentity => ControlFlowRiskScopeIdentityAfterInsertWithoutIdentityRuleId,
        ControlFlowRiskFindingKind.MoneyMultiplicationRounded => ControlFlowRiskMoneyMultiplicationRoundedRuleId,
        ControlFlowRiskFindingKind.StringBuiltinNullForLiteral => ControlFlowRiskStringBuiltinNullForLiteralRuleId,
        ControlFlowRiskFindingKind.RandSequentialSeed => ControlFlowRiskRandSequentialSeedRuleId,
        ControlFlowRiskFindingKind.HashBytesUnknownAlgorithm => ControlFlowRiskHashBytesUnknownAlgorithmRuleId,
        ControlFlowRiskFindingKind.UnistrOutOfRangeCodePoint => ControlFlowRiskUnistrOutOfRangeCodePointRuleId,
        ControlFlowRiskFindingKind.ProcOutputKeywordOmitted => ControlFlowRiskProcOutputKeywordOmittedRuleId,
        ControlFlowRiskFindingKind.ColumnsUpdatedByteOrder => ControlFlowRiskColumnsUpdatedByteOrderRuleId,
        ControlFlowRiskFindingKind.CryptoFunctionNullOverwritesColumn => ControlFlowRiskCryptoFunctionNullOverwritesColumnRuleId,
        ControlFlowRiskFindingKind.EomonthNullMonthAsZero => ControlFlowRiskEomonthNullMonthAsZeroRuleId,
        ControlFlowRiskFindingKind.DecompressEmptyBinaryNoError => ControlFlowRiskDecompressEmptyBinaryNoErrorRuleId,
        ControlFlowRiskFindingKind.SetBitInvalidValue => ControlFlowRiskSetBitInvalidValueRuleId,
        ControlFlowRiskFindingKind.StuffNullReplacementDeletesChars => ControlFlowRiskStuffNullReplacementDeletesCharsRuleId,
        ControlFlowRiskFindingKind.RoundNullFunctionIgnored => ControlFlowRiskRoundNullFunctionIgnoredRuleId,
        ControlFlowRiskFindingKind.MoneyLiteralRounding => ControlFlowRiskMoneyLiteralRoundingRuleId,
        ControlFlowRiskFindingKind.DateTimeFromPartsMsRounding => ControlFlowRiskDateTimeFromPartsMsRoundingRuleId,
        ControlFlowRiskFindingKind.TryParseIntAcceptsZeroFraction => ControlFlowRiskTryParseIntAcceptsZeroFractionRuleId,
        ControlFlowRiskFindingKind.StrOutOfRangeReturnsNull => ControlFlowRiskStrOutOfRangeReturnsNullRuleId,
        ControlFlowRiskFindingKind.Base64EncodeNullUrlSafe => ControlFlowRiskBase64EncodeNullUrlSafeRuleId,
        ControlFlowRiskFindingKind.RegexpInstrNullOption => ControlFlowRiskRegexpInstrNullOptionRuleId,
        ControlFlowRiskFindingKind.DateBucketFractionalWidth => ControlFlowRiskDateBucketFractionalWidthRuleId,
        ControlFlowRiskFindingKind.RoundFractionalFunction => ControlFlowRiskRoundFractionalFunctionRuleId,
        ControlFlowRiskFindingKind.PatindexNullTextReturnsZero => ControlFlowRiskPatindexNullTextReturnsZeroRuleId,
        ControlFlowRiskFindingKind.JsonModifyNativeNullPath => ControlFlowRiskJsonModifyNativeNullPathRuleId,
        ControlFlowRiskFindingKind.StringAggNullSeparator => ControlFlowRiskStringAggNullSeparatorRuleId,
        ControlFlowRiskFindingKind.NcharLoneSurrogate => ControlFlowRiskNcharLoneSurrogateRuleId,
        ControlFlowRiskFindingKind.RegexpReplaceEmptyPattern => ControlFlowRiskRegexpReplaceEmptyPatternRuleId,
        ControlFlowRiskFindingKind.RegexpLikeUnicodePatternOnVarChar => ControlFlowRiskRegexpLikeUnicodePatternOnVarCharRuleId,
        ControlFlowRiskFindingKind.StrNullDecimalAsZero => ControlFlowRiskStrNullDecimalAsZeroRuleId,
        ControlFlowRiskFindingKind.FormatMessageNullArgAsText => ControlFlowRiskFormatMessageNullArgAsTextRuleId,
        ControlFlowRiskFindingKind.UnicodeSurrogateSplit => ControlFlowRiskUnicodeSurrogateSplitRuleId,
        ControlFlowRiskFindingKind.QuotenameInvalidQuoteReturnsNull => ControlFlowRiskQuotenameInvalidQuoteReturnsNullRuleId,
        ControlFlowRiskFindingKind.ChangeTrackingMaskNullArgs => ControlFlowRiskChangeTrackingMaskNullArgsRuleId,
        ControlFlowRiskFindingKind.VerifySignedNullReturnsZero => ControlFlowRiskVerifySignedNullReturnsZeroRuleId,
        ControlFlowRiskFindingKind.TextvalidNullReturnsZero => ControlFlowRiskTextvalidNullReturnsZeroRuleId,
        ControlFlowRiskFindingKind.TryParseFloatRejectsThousands => ControlFlowRiskTryParseFloatRejectsThousandsRuleId,
        ControlFlowRiskFindingKind.TryParseTimeOnlyDefaultsToday => ControlFlowRiskTryParseTimeOnlyDefaultsTodayRuleId,
        ControlFlowRiskFindingKind.ForXmlMissingType => ControlFlowRiskForXmlMissingTypeRuleId,
        ControlFlowRiskFindingKind.ReverseSplitsSurrogates => ControlFlowRiskReverseSplitsSurrogatesRuleId,
        ControlFlowRiskFindingKind.RaiserrorLowSeverityLeavesErrorZero => ControlFlowRiskRaiserrorLowSeverityLeavesErrorZeroRuleId,
        ControlFlowRiskFindingKind.LikeOnDateTimeDigitPattern => ControlFlowRiskLikeOnDateTimeDigitPatternRuleId,
        _ => throw new ArgumentOutOfRangeException(nameof(kind), kind, "Unhandled ControlFlowRiskFindingKind."),
    };
    public static string QueryAntiPatternRuleId(QueryAntiPatternFindingKind kind) => kind switch
    {
        QueryAntiPatternFindingKind.TableVariablePspSkip => QueryAntiPatternTableVariablePspSkipRuleId,
        QueryAntiPatternFindingKind.TableVariableLowCompatEstimate => QueryAntiPatternTableVariableLowCompatEstimateRuleId,
        QueryAntiPatternFindingKind.TableVariableStaleEstimateInLoop => QueryAntiPatternTableVariableStaleEstimateInLoopRuleId,
        QueryAntiPatternFindingKind.RbarSingleRowLoopDml => QueryAntiPatternRbarSingleRowLoopDmlRuleId,
        QueryAntiPatternFindingKind.CountStarVariableExistenceCheck => QueryAntiPatternCountStarVariableExistenceCheckRuleId,
        QueryAntiPatternFindingKind.DistinctMaskingJoinFanout => QueryAntiPatternDistinctMaskingJoinFanoutRuleId,
        QueryAntiPatternFindingKind.UnqualifiedTableReference => QueryAntiPatternUnqualifiedTableReferenceRuleId,
        QueryAntiPatternFindingKind.MergeMissingHoldlock => QueryAntiPatternMergeMissingHoldlockRuleId,
        QueryAntiPatternFindingKind.MultiRowInsertIgnoreDupKeyDrop => QueryAntiPatternMultiRowInsertIgnoreDupKeyDropRuleId,
        QueryAntiPatternFindingKind.CursorModelDowngraded => QueryAntiPatternCursorModelDowngradedRuleId,
        QueryAntiPatternFindingKind.TableVariableInFunctionEstimate => QueryAntiPatternTableVariableInFunctionEstimateRuleId,
        QueryAntiPatternFindingKind.GroupByAllRereads => QueryAntiPatternGroupByAllRereadsRuleId,
        QueryAntiPatternFindingKind.TempTableCacheDefeatedByDdl => QueryAntiPatternTempTableCacheDefeatedByDdlRuleId,
        QueryAntiPatternFindingKind.ChecksumComparison => QueryAntiPatternChecksumComparisonRuleId,
        _ => throw new ArgumentOutOfRangeException(nameof(kind), kind, "Unhandled QueryAntiPatternFindingKind."),
    };
    public static string IndexCoverageRuleId(IndexCoverageFindingKind kind) => kind switch
    {
        IndexCoverageFindingKind.KeyLookupProneIndex => IndexCoverageKeyLookupProneIndexRuleId,
        _ => throw new ArgumentOutOfRangeException(nameof(kind), kind, "Unhandled IndexCoverageFindingKind."),
    };
    public static string TriggerCorrectnessRuleId(TriggerCorrectnessFindingKind kind) => kind switch
    {
        TriggerCorrectnessFindingKind.MultiRowUnsafeSingleRowAssignment => TriggerCorrectnessMultiRowUnsafeSingleRowAssignmentRuleId,
        TriggerCorrectnessFindingKind.MultiRowUnsafeKeyedDml => TriggerCorrectnessMultiRowUnsafeKeyedDmlRuleId,
        TriggerCorrectnessFindingKind.InsteadOfInsertFilteredNoRejectPath => TriggerCorrectnessInsteadOfInsertFilteredNoRejectPathRuleId,
        TriggerCorrectnessFindingKind.UpdateFunctionWithoutValueComparison => TriggerCorrectnessUpdateFunctionWithoutValueComparisonRuleId,
        _ => throw new ArgumentOutOfRangeException(nameof(kind), kind, "Unhandled TriggerCorrectnessFindingKind."),
    };
    public static string UntrustedConstraintRuleId(UntrustedConstraintFindingKind kind) => kind switch
    {
        UntrustedConstraintFindingKind.CheckConstraint => UntrustedCheckConstraintRuleId,
        UntrustedConstraintFindingKind.ForeignKey => UntrustedForeignKeyRuleId,
        _ => throw new ArgumentOutOfRangeException(nameof(kind), kind, "Unhandled UntrustedConstraintFindingKind."),
    };
    public static string CheckConstraintRuleId(CheckConstraintFindingKind kind) => kind switch
    {
        CheckConstraintFindingKind.NullNotHandled => CheckConstraintNullNotHandledRuleId,
        _ => throw new ArgumentOutOfRangeException(nameof(kind), kind, "Unhandled CheckConstraintFindingKind."),
    };
    public static string CheckConstraintPredicateContradictionRuleId(CheckConstraintPredicateContradictionKind kind) => kind switch
    {
        CheckConstraintPredicateContradictionKind.CheckConstraintInterval => CheckConstraintPredicateContradictionIntervalRuleId,
        CheckConstraintPredicateContradictionKind.NotNullConstraint => NotNullPredicateContradictionRuleId,
        _ => throw new ArgumentOutOfRangeException(nameof(kind), kind, "Unhandled CheckConstraintPredicateContradictionKind."),
    };
    public static string TvfFenceRuleId(TvfFenceFindingKind kind) => kind switch
    {
        TvfFenceFindingKind.CorrelatedApply => TvfFenceCorrelatedApplyRuleId,
        TvfFenceFindingKind.NestedUnderViewOrTvf => TvfFenceNestedUnderViewOrTvfRuleId,
        _ => throw new ArgumentOutOfRangeException(nameof(kind), kind, "Unhandled TvfFenceFindingKind."),
    };
    public static string ScalarUdfRuleId(ScalarUdfFindingKind kind) => kind switch
    {
        ScalarUdfFindingKind.PredicateInvocation => ScalarUdfPredicateInvocationRuleId,
        ScalarUdfFindingKind.NestedUnderViewOrTvf => ScalarUdfNestedUnderViewOrTvfRuleId,
        ScalarUdfFindingKind.SchemaDependency => ScalarUdfSchemaDependencyRuleId,
        ScalarUdfFindingKind.ProjectionInvocation => ScalarUdfProjectionInvocationRuleId,
        _ => throw new ArgumentOutOfRangeException(nameof(kind), kind, "Unhandled ScalarUdfFindingKind."),
    };
    public static string WriteLossRuleId(WriteLossKind kind) => kind switch
    {
        WriteLossKind.UnicodeToNonUnicodeReplacement => WriteLossUnicodeReplacementRuleId,
        WriteLossKind.ApproximateToExactTruncation => WriteLossApproximateTruncationRuleId,
        WriteLossKind.NumericScaleNarrowing => WriteLossNumericScaleNarrowingRuleId,
        WriteLossKind.TemporalPrecisionLoss => WriteLossTemporalPrecisionLossRuleId,
        WriteLossKind.LengthTruncation => WriteLossLengthTruncationRuleId,
        WriteLossKind.TemporalScaleNarrowing => WriteLossTemporalScaleNarrowingRuleId,
        WriteLossKind.TemporalOffsetDropped => WriteLossTemporalOffsetDroppedRuleId,
        WriteLossKind.SmallDateTimeRounding => WriteLossSmallDateTimeRoundingRuleId,
        WriteLossKind.ExactToApproximatePrecisionLoss => WriteLossExactToApproximateRuleId,
        WriteLossKind.NumericToBit => WriteLossNumericToBitRuleId,
        WriteLossKind.TextConversionPrecisionLoss => WriteLossTextConversionRuleId,
        WriteLossKind.ConcatenationTruncation => WriteLossConcatenationTruncationRuleId,
        WriteLossKind.QuoteNameNull => WriteLossQuoteNameNullRuleId,
        WriteLossKind.LikeRangeMatchesBeyondAscii => WriteLossLikeRangeRuleId,
        WriteLossKind.StrOutputLoss => WriteLossStrOutputRuleId,
        WriteLossKind.PercentileContRounding => WriteLossPercentileContRoundingRuleId,
        WriteLossKind.ProductScaleNarrowing => WriteLossProductScaleRuleId,
        WriteLossKind.BinaryChecksumIgnoredArgument => WriteLossBinaryChecksumIgnoredRuleId,
        WriteLossKind.FormatMinutesAsMonth => WriteLossFormatMinutesRuleId,
        WriteLossKind.FormatMessageTruncation => WriteLossFormatMessageRuleId,
        WriteLossKind.JsonValueNull => WriteLossJsonValueNullRuleId,
        WriteLossKind.OpenJsonTruncation => WriteLossOpenJsonRuleId,
        WriteLossKind.MoneyDivision => WriteLossMoneyDivisionRuleId,
        WriteLossKind.DateAddFractionDropped => WriteLossDateAddFractionRuleId,
        WriteLossKind.DateAddNoEffect => WriteLossDateAddNoEffectRuleId,
        WriteLossKind.TryConversionNullUnderNumericRoundAbort => WriteLossTryConversionRoundAbortRuleId,
        WriteLossKind.DecimalScaleCut => WriteLossDecimalScaleRuleId,
        WriteLossKind.PowerResultTruncated => WriteLossPowerResultRuleId,
        WriteLossKind.ShiftClearsAllBits => WriteLossShiftClearsAllBitsRuleId,
        WriteLossKind.CharacterCodeNull => WriteLossCharacterCodeNullRuleId,
        WriteLossKind.BlankTextConvertedToDefault => WriteLossBlankTextRuleId,
        WriteLossKind.MoneyTextCommaIgnored => WriteLossMoneyTextCommaRuleId,
        _ => throw new ArgumentOutOfRangeException(nameof(kind), kind, "Unhandled WriteLossKind."),
    };
    public const string Tier1FunctionWrappedColumnRuleId = "silentscan/tier1/function-wrapped-column";
    public const string Tier1CastOrConvertOnColumnRuleId = "silentscan/tier1/cast-or-convert-on-column";
    public const string Tier1ColumnArithmeticRuleId = "silentscan/tier1/column-arithmetic";
    public const string Tier1LeadingWildcardLikeRuleId = "silentscan/tier1/leading-wildcard-like";
    public const string Tier1RegexpPatternNoLiteralPrefixRuleId = "silentscan/tier1/regexp-pattern-no-literal-prefix";
    public const string Tier1RegexpSeekDropsMatchesRuleId = "silentscan/tier1/regexp-seek-drops-matches";
    public const string Tier1LikeSeekDropsMatchesRuleId = "silentscan/tier1/like-seek-drops-matches";
    public const string Tier1CaseFoldOnColumnRuleId ="silentscan/tier1/case-fold-on-column";
    public const string Tier1DateFunctionOnColumnRuleId = "silentscan/tier1/date-function-on-column";
    public const string Tier1CharindexOrLeftOnColumnRuleId = "silentscan/tier1/charindex-or-left-on-column";
    public const string Tier1PartitionEliminationLostRuleId = "silentscan/tier1/partition-elimination-lost";
    public const string Tier1PartitionedViewMemberEliminationLostRuleId = "silentscan/tier1/partitioned-view-member-elimination-lost";
    public const string Tier1SpatialIndexBypassedRuleId = "silentscan/tier1/spatial-index-bypassed";
    public const string Tier1SpatialNearestNeighborNotIndexedRuleId = "silentscan/tier1/spatial-nearest-neighbor-not-indexed";
    public const string Tier1SpatialNearestNeighborTargetNotConstantRuleId = "silentscan/tier1/spatial-nearest-neighbor-target-not-constant";
    public const string Tier1SelectiveXmlIndexTypeMismatchRuleId = "silentscan/tier1/selective-xml-index-type-mismatch";
    public const string Tier1JsonIndexPathNotCoveredRuleId = "silentscan/tier1/json-index-path-not-covered";
    public static string Tier1RuleId(SargabilityFindingKind kind) => kind switch
    {
        SargabilityFindingKind.FunctionWrappedColumn => Tier1FunctionWrappedColumnRuleId,
        SargabilityFindingKind.CastOrConvertOnColumn => Tier1CastOrConvertOnColumnRuleId,
        SargabilityFindingKind.ColumnArithmetic => Tier1ColumnArithmeticRuleId,
        SargabilityFindingKind.LeadingWildcardLike => Tier1LeadingWildcardLikeRuleId,
        SargabilityFindingKind.RegexpPatternNoLiteralPrefix => Tier1RegexpPatternNoLiteralPrefixRuleId,
        SargabilityFindingKind.RegexpSeekDropsMatches => Tier1RegexpSeekDropsMatchesRuleId,
        SargabilityFindingKind.LikeSeekDropsMatches => Tier1LikeSeekDropsMatchesRuleId,
        SargabilityFindingKind.CaseFoldOnColumn => Tier1CaseFoldOnColumnRuleId,
        SargabilityFindingKind.DateFunctionOnColumn => Tier1DateFunctionOnColumnRuleId,
        SargabilityFindingKind.CharindexOrLeftOnColumn => Tier1CharindexOrLeftOnColumnRuleId,
        SargabilityFindingKind.PartitionEliminationLost => Tier1PartitionEliminationLostRuleId,
        SargabilityFindingKind.PartitionedViewMemberEliminationLost => Tier1PartitionedViewMemberEliminationLostRuleId,
        SargabilityFindingKind.SpatialIndexBypassed => Tier1SpatialIndexBypassedRuleId,
        SargabilityFindingKind.SpatialNearestNeighborNotIndexed => Tier1SpatialNearestNeighborNotIndexedRuleId,
        SargabilityFindingKind.SpatialNearestNeighborTargetNotConstant => Tier1SpatialNearestNeighborTargetNotConstantRuleId,
        SargabilityFindingKind.SelectiveXmlIndexTypeMismatch => Tier1SelectiveXmlIndexTypeMismatchRuleId,
        SargabilityFindingKind.JsonIndexPathNotCovered => Tier1JsonIndexPathNotCoveredRuleId,
        _ => throw new ArgumentOutOfRangeException(nameof(kind), kind, "Unhandled SargabilityFindingKind."),
    };
    public const string VerdictScanForcedRuleId = "silentscan/verdict/scan-forced";
    public const string VerdictRangeSeekRuleId = "silentscan/verdict/range-seek";
    public const string VerdictSeekPreservedRuleId = "silentscan/verdict/seek-preserved";
    public static string VerdictRuleId(Verdict verdict) => verdict switch
    {
        Verdict.ScanForced => VerdictScanForcedRuleId,
        Verdict.RangeSeek => VerdictRangeSeekRuleId,
        Verdict.SeekPreserved => VerdictSeekPreservedRuleId,
        _ => throw new ArgumentOutOfRangeException(nameof(verdict), verdict, "Unhandled Verdict."),
    };
}
