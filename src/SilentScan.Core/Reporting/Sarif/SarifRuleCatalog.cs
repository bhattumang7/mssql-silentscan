using SilentScan.Core.Predicates;
using SilentScan.Core.Rules;

namespace SilentScan.Core.Reporting.Sarif;

public static class SarifRuleCatalog
{
    public const string ExpressionDerivedRuleId = FindingRuleIds.ExpressionDerivedRuleId;
    public const string WriteLossUnicodeReplacementRuleId = FindingRuleIds.WriteLossUnicodeReplacementRuleId;
    public const string WriteLossApproximateTruncationRuleId = FindingRuleIds.WriteLossApproximateTruncationRuleId;
    public const string WriteLossNumericScaleNarrowingRuleId = FindingRuleIds.WriteLossNumericScaleNarrowingRuleId;
    public const string WriteLossTemporalPrecisionLossRuleId = FindingRuleIds.WriteLossTemporalPrecisionLossRuleId;
    public const string WriteLossLengthTruncationRuleId = FindingRuleIds.WriteLossLengthTruncationRuleId;
    public const string WriteLossExactToApproximateRuleId = FindingRuleIds.WriteLossExactToApproximateRuleId;
    public const string WriteLossNumericToBitRuleId = FindingRuleIds.WriteLossNumericToBitRuleId;
    public const string WriteLossTextConversionRuleId = FindingRuleIds.WriteLossTextConversionRuleId;
    public const string WriteLossConcatenationTruncationRuleId = FindingRuleIds.WriteLossConcatenationTruncationRuleId;
    public const string WriteLossQuoteNameNullRuleId = FindingRuleIds.WriteLossQuoteNameNullRuleId;
    public const string WriteLossLikeRangeRuleId = FindingRuleIds.WriteLossLikeRangeRuleId;
    public const string WriteLossStrOutputRuleId = FindingRuleIds.WriteLossStrOutputRuleId;
    public const string WriteLossFormatMinutesRuleId = FindingRuleIds.WriteLossFormatMinutesRuleId;
    public const string WriteLossFormatMessageRuleId = FindingRuleIds.WriteLossFormatMessageRuleId;
    public const string WriteLossJsonValueNullRuleId = FindingRuleIds.WriteLossJsonValueNullRuleId;
    public const string WriteLossOpenJsonRuleId = FindingRuleIds.WriteLossOpenJsonRuleId;
    public const string WriteLossPowerResultRuleId = FindingRuleIds.WriteLossPowerResultRuleId;
    public const string WriteLossBlankTextRuleId = FindingRuleIds.WriteLossBlankTextRuleId;
    public const string WriteLossMoneyTextCommaRuleId = FindingRuleIds.WriteLossMoneyTextCommaRuleId;
    public const string WriteLossShiftClearsAllBitsRuleId = FindingRuleIds.WriteLossShiftClearsAllBitsRuleId;
    public const string WriteLossCharacterCodeNullRuleId = FindingRuleIds.WriteLossCharacterCodeNullRuleId;
    public const string WriteLossMoneyDivisionRuleId = FindingRuleIds.WriteLossMoneyDivisionRuleId;
    public const string WriteLossDateAddFractionRuleId = FindingRuleIds.WriteLossDateAddFractionRuleId;
    public const string WriteLossDateAddNoEffectRuleId = FindingRuleIds.WriteLossDateAddNoEffectRuleId;
    public const string WriteLossTryConversionRoundAbortRuleId = FindingRuleIds.WriteLossTryConversionRoundAbortRuleId;
    public const string WriteLossDecimalScaleRuleId = FindingRuleIds.WriteLossDecimalScaleRuleId;
    public const string QueryAntiPatternChecksumComparisonRuleId = FindingRuleIds.QueryAntiPatternChecksumComparisonRuleId;
    public const string WriteLossTemporalScaleNarrowingRuleId = FindingRuleIds.WriteLossTemporalScaleNarrowingRuleId;
    public const string WriteLossTemporalOffsetDroppedRuleId = FindingRuleIds.WriteLossTemporalOffsetDroppedRuleId;
    public const string WriteLossSmallDateTimeRoundingRuleId = FindingRuleIds.WriteLossSmallDateTimeRoundingRuleId;
    public const string TvfFenceCorrelatedApplyRuleId = FindingRuleIds.TvfFenceCorrelatedApplyRuleId;
    public const string TvfFenceNestedUnderViewOrTvfRuleId = FindingRuleIds.TvfFenceNestedUnderViewOrTvfRuleId;
    public const string ScalarUdfPredicateInvocationRuleId = FindingRuleIds.ScalarUdfPredicateInvocationRuleId;
    public const string ScalarUdfNestedUnderViewOrTvfRuleId = FindingRuleIds.ScalarUdfNestedUnderViewOrTvfRuleId;
    public const string ScalarUdfSchemaDependencyRuleId = FindingRuleIds.ScalarUdfSchemaDependencyRuleId;
    public const string ScalarUdfProjectionInvocationRuleId = FindingRuleIds.ScalarUdfProjectionInvocationRuleId;
    public const string ColumnAnsiPaddingOffRuleId = FindingRuleIds.ColumnAnsiPaddingOffRuleId;
    public const string ProcCallArgumentMismatchRuleId = FindingRuleIds.ProcCallArgumentMismatchRuleId;
    public const string TvfCallArgumentMismatchRuleId = FindingRuleIds.TvfCallArgumentMismatchRuleId;
    public const string ScalarFunctionArgumentMismatchRuleId = FindingRuleIds.ScalarFunctionArgumentMismatchRuleId;
    public const string ProcCallTableValuedArgumentMismatchRuleId = FindingRuleIds.ProcCallTableValuedArgumentMismatchRuleId;
    public const string SpExecuteSqlParameterMismatchRuleId = FindingRuleIds.SpExecuteSqlParameterMismatchRuleId;
    public const string TemporalBoundaryPrecisionRuleId = FindingRuleIds.TemporalBoundaryPrecisionRuleId;
    public static string MaxTypedColumnRuleId(NonIndexableColumnFindingKind kind) => FindingRuleIds.MaxTypedColumnRuleId(kind);
    public static string DynamicDataMaskingRuleId(DynamicDataMaskingFindingKind kind) => FindingRuleIds.DynamicDataMaskingRuleId(kind);
    public const string FloatEqualityRuleId = FindingRuleIds.FloatEqualityRuleId;
    public const string DateTimeEqualityRuleId = FindingRuleIds.DateTimeEqualityRuleId;
    public const string ConvertNullStyleRuleId = FindingRuleIds.ConvertNullStyleRuleId;
    public const string DatetimeSubsecondPartRuleId = FindingRuleIds.DatetimeSubsecondPartRuleId;
    public const string DatetimeConversionRoundingRuleId = FindingRuleIds.DatetimeConversionRoundingRuleId;
    public const string FloatToDecimalDigitsRuleId = FindingRuleIds.FloatToDecimalDigitsRuleId;
    public const string SmallmoneyProductSignRuleId = FindingRuleIds.SmallmoneyProductSignRuleId;
    public const string BigintRoundLengthRuleId = FindingRuleIds.BigintRoundLengthRuleId;
    public const string StringBitSignOrSpaceRuleId = FindingRuleIds.StringBitSignOrSpaceRuleId;
    public const string XmlExistNullPolarityRuleId = FindingRuleIds.XmlExistNullPolarityRuleId;
    public const string DbcsSubstringEmptyVsNullRuleId = FindingRuleIds.DbcsSubstringEmptyVsNullRuleId;
    public const string OpenXmlAliasDecimalScaleRuleId = FindingRuleIds.OpenXmlAliasDecimalScaleRuleId;
    public const string SoundexAlgorithmChangeRuleId = FindingRuleIds.SoundexAlgorithmChangeRuleId;
    public const string DateToStringLanguageRuleId = FindingRuleIds.DateToStringLanguageRuleId;
    public const string MergeActionCollationRuleId = FindingRuleIds.MergeActionCollationRuleId;
    public const string MstvfFixedEstimateRuleId = FindingRuleIds.MstvfFixedEstimateRuleId;
    public const string SpatialSridFilterBelow140RuleId = FindingRuleIds.SpatialSridFilterBelow140RuleId;
    public const string OrIndexUnionLimitBelow160RuleId = FindingRuleIds.OrIndexUnionLimitBelow160RuleId;
    public const string NcciWideDmlBelow140RuleId = FindingRuleIds.NcciWideDmlBelow140RuleId;
    public static string LevelSemanticsRuleId(LevelSemanticsKind kind) => FindingRuleIds.LevelSemanticsRuleId(kind);
    public const string ExactApproximateComparisonRuleId = FindingRuleIds.ExactApproximateComparisonRuleId;
    public const string FloatOrderDependentAggregateRuleId = FindingRuleIds.FloatOrderDependentAggregateRuleId;
    public const string IsNullReplacementValueTruncationRuleId = FindingRuleIds.IsNullReplacementValueTruncationRuleId;
    public const string MemoryOptimizedSchemaOnlyDurabilityRuleId = FindingRuleIds.MemoryOptimizedSchemaOnlyDurabilityRuleId;
    public const string QueryAntiPatternTableVariableLowCompatEstimateRuleId = FindingRuleIds.QueryAntiPatternTableVariableLowCompatEstimateRuleId;
    public const string QueryAntiPatternTableVariablePspSkipRuleId = FindingRuleIds.QueryAntiPatternTableVariablePspSkipRuleId;
    public const string QueryAntiPatternTableVariableStaleEstimateInLoopRuleId = FindingRuleIds.QueryAntiPatternTableVariableStaleEstimateInLoopRuleId;
    public const string QueryAntiPatternRbarSingleRowLoopDmlRuleId = FindingRuleIds.QueryAntiPatternRbarSingleRowLoopDmlRuleId;
    public const string QueryAntiPatternCountStarVariableExistenceCheckRuleId = FindingRuleIds.QueryAntiPatternCountStarVariableExistenceCheckRuleId;
    public const string QueryAntiPatternDistinctMaskingJoinFanoutRuleId = FindingRuleIds.QueryAntiPatternDistinctMaskingJoinFanoutRuleId;
    public const string QueryAntiPatternUnqualifiedTableReferenceRuleId = FindingRuleIds.QueryAntiPatternUnqualifiedTableReferenceRuleId;
    public const string QueryAntiPatternMergeMissingHoldlockRuleId = FindingRuleIds.QueryAntiPatternMergeMissingHoldlockRuleId;
    public const string QueryAntiPatternMultiRowInsertIgnoreDupKeyDropRuleId = FindingRuleIds.QueryAntiPatternMultiRowInsertIgnoreDupKeyDropRuleId;
    public const string QueryAntiPatternCursorModelDowngradedRuleId = FindingRuleIds.QueryAntiPatternCursorModelDowngradedRuleId;
    public const string QueryAntiPatternTableVariableInFunctionEstimateRuleId = FindingRuleIds.QueryAntiPatternTableVariableInFunctionEstimateRuleId;
    public const string QueryAntiPatternGroupByAllRereadsRuleId = FindingRuleIds.QueryAntiPatternGroupByAllRereadsRuleId;
    public const string QueryAntiPatternTempTableCacheDefeatedByDdlRuleId = FindingRuleIds.QueryAntiPatternTempTableCacheDefeatedByDdlRuleId;
    public const string IndexCoverageKeyLookupProneIndexRuleId = FindingRuleIds.IndexCoverageKeyLookupProneIndexRuleId;
    public const string TriggerCorrectnessMultiRowUnsafeSingleRowAssignmentRuleId = FindingRuleIds.TriggerCorrectnessMultiRowUnsafeSingleRowAssignmentRuleId;
    public const string TriggerCorrectnessMultiRowUnsafeKeyedDmlRuleId = FindingRuleIds.TriggerCorrectnessMultiRowUnsafeKeyedDmlRuleId;
    public const string TriggerCorrectnessInsteadOfInsertFilteredNoRejectPathRuleId = FindingRuleIds.TriggerCorrectnessInsteadOfInsertFilteredNoRejectPathRuleId;
    public const string TriggerCorrectnessUpdateFunctionWithoutValueComparisonRuleId = FindingRuleIds.TriggerCorrectnessUpdateFunctionWithoutValueComparisonRuleId;
    public const string UnderLengthParameterRuleId = FindingRuleIds.UnderLengthParameterRuleId;
    public const string AnsiPaddingMismatchRuleId = FindingRuleIds.AnsiPaddingMismatchRuleId;
    public const string CatchAllPredicateRuleId = FindingRuleIds.CatchAllPredicateRuleId;
    public const string LocalVariablePredicateRuleId = FindingRuleIds.LocalVariablePredicateRuleId;
    public const string FilteredIndexParameterMismatchRuleId = FindingRuleIds.FilteredIndexParameterMismatchRuleId;
    public const string ParameterReassignmentPredicateRuleId = FindingRuleIds.ParameterReassignmentPredicateRuleId;
    public const string DeprecatedSyntaxEqualsNullComparisonRuleId = FindingRuleIds.DeprecatedSyntaxEqualsNullComparisonRuleId;
    public const string DeprecatedSyntaxNotEqualsNullComparisonRuleId = FindingRuleIds.DeprecatedSyntaxNotEqualsNullComparisonRuleId;
    public const string ControlFlowRiskDirtyReadIsolationHintRuleId = FindingRuleIds.ControlFlowRiskDirtyReadIsolationHintRuleId;
    public const string ControlFlowRiskReadCommittedLockRevertsRowVersioningRuleId = FindingRuleIds.ControlFlowRiskReadCommittedLockRevertsRowVersioningRuleId;
    public const string ControlFlowRiskLegacyIdentityIntrinsicRuleId = FindingRuleIds.ControlFlowRiskLegacyIdentityIntrinsicRuleId;
    public const string ControlFlowRiskCaseExpressionMissingElseRuleId = FindingRuleIds.ControlFlowRiskCaseExpressionMissingElseRuleId;
    public const string ControlFlowRiskNonDeterministicCaseInputRuleId = FindingRuleIds.ControlFlowRiskNonDeterministicCaseInputRuleId;
    public const string ControlFlowRiskGlobalReadAfterResettingStatementRuleId = FindingRuleIds.ControlFlowRiskGlobalReadAfterResettingStatementRuleId;
    public const string ControlFlowRiskSubqueryColumnBindsToOuterQueryRuleId = FindingRuleIds.ControlFlowRiskSubqueryColumnBindsToOuterQueryRuleId;
    public const string ControlFlowRiskLikeOnDateTimeDigitPatternRuleId = FindingRuleIds.ControlFlowRiskLikeOnDateTimeDigitPatternRuleId;
    public const string ControlFlowRiskInsertTopIgnoresOrderByRuleId = FindingRuleIds.ControlFlowRiskInsertTopIgnoresOrderByRuleId;
    public const string ControlFlowRiskProcedureReturnCoercedRuleId = FindingRuleIds.ControlFlowRiskProcedureReturnCoercedRuleId;
    public const string ControlFlowRiskSetRowCountWithoutOrderByRuleId = FindingRuleIds.ControlFlowRiskSetRowCountWithoutOrderByRuleId;
    public const string ControlFlowRiskCursorLoopReadsAnotherFetchStatusRuleId = FindingRuleIds.ControlFlowRiskCursorLoopReadsAnotherFetchStatusRuleId;
    public const string ControlFlowRiskBulkInsertSkipsConstraintsRuleId = FindingRuleIds.ControlFlowRiskBulkInsertSkipsConstraintsRuleId;
    public const string ControlFlowRiskLagLeadDefaultConvertedRuleId = FindingRuleIds.ControlFlowRiskLagLeadDefaultConvertedRuleId;
    public const string ControlFlowRiskDateTimeFloorByIntegerCastRuleId = FindingRuleIds.ControlFlowRiskDateTimeFloorByIntegerCastRuleId;
    public const string ControlFlowRiskChooseNondeterministicIndexRuleId = FindingRuleIds.ControlFlowRiskChooseNondeterministicIndexRuleId;
    public const string ControlFlowRiskDynamicSetHasNoEffectRuleId = FindingRuleIds.ControlFlowRiskDynamicSetHasNoEffectRuleId;
    public const string ControlFlowRiskIntegerRadiansDegreesRuleId = FindingRuleIds.ControlFlowRiskIntegerRadiansDegreesRuleId;
    public const string ControlFlowRiskNonDeterministicOperandCopiedRuleId = FindingRuleIds.ControlFlowRiskNonDeterministicOperandCopiedRuleId;
    public const string ControlFlowRiskBranchTypeMergeLossRuleId = FindingRuleIds.ControlFlowRiskBranchTypeMergeLossRuleId;
    public const string ControlFlowRiskAggregateDecimalScaleCutRuleId = FindingRuleIds.ControlFlowRiskAggregateDecimalScaleCutRuleId;
    public const string ControlFlowRiskOrderByNameBindsToConvertedAliasRuleId = FindingRuleIds.ControlFlowRiskOrderByNameBindsToConvertedAliasRuleId;
    public const string ControlFlowRiskSubqueryColumnComparedWithItselfRuleId = FindingRuleIds.ControlFlowRiskSubqueryColumnComparedWithItselfRuleId;
    public const string ControlFlowRiskIntegerAverageConvertedToFractionRuleId = FindingRuleIds.ControlFlowRiskIntegerAverageConvertedToFractionRuleId;
    public const string ControlFlowRiskIntegerDivisionConvertedToFractionRuleId = FindingRuleIds.ControlFlowRiskIntegerDivisionConvertedToFractionRuleId;    public const string NotInNullableSubqueryRuleId = FindingRuleIds.NotInNullableSubqueryRuleId;
    public const string ControlFlowRiskIntegerQuotientRoundedRuleId = FindingRuleIds.ControlFlowRiskIntegerQuotientRoundedRuleId;
    public const string ControlFlowRiskBulkInsertSkipsTriggersRuleId = FindingRuleIds.ControlFlowRiskBulkInsertSkipsTriggersRuleId;
    public const string ControlFlowRiskIsNumericAcceptsNonNumbersRuleId = FindingRuleIds.ControlFlowRiskIsNumericAcceptsNonNumbersRuleId;
    public const string ControlFlowRiskColonFractionReadAsMillisecondsRuleId = FindingRuleIds.ControlFlowRiskColonFractionReadAsMillisecondsRuleId;
    public const string ControlFlowRiskDateDiffCountsUtcBoundariesRuleId = FindingRuleIds.ControlFlowRiskDateDiffCountsUtcBoundariesRuleId;
    public const string ControlFlowRiskNoExecSkipsRestOfModuleRuleId = FindingRuleIds.ControlFlowRiskNoExecSkipsRestOfModuleRuleId;
    public const string ControlFlowRiskToDateTimeOffsetRelabelsRuleId = FindingRuleIds.ControlFlowRiskToDateTimeOffsetRelabelsRuleId;
    public const string ControlFlowRiskEmptyStringComparedAsZeroRuleId = FindingRuleIds.ControlFlowRiskEmptyStringComparedAsZeroRuleId;
    public const string ControlFlowRiskHashOfNarrowAndUnicodeTextComparedRuleId = FindingRuleIds.ControlFlowRiskHashOfNarrowAndUnicodeTextComparedRuleId;
    public const string ControlFlowRiskRandSameForEveryRowRuleId = FindingRuleIds.ControlFlowRiskRandSameForEveryRowRuleId;
    public const string ControlFlowRiskTrailingSpaceSeparatorCutByLenRuleId = FindingRuleIds.ControlFlowRiskTrailingSpaceSeparatorCutByLenRuleId;
    public const string ControlFlowRiskIntegerQuotientComparedWithFractionRuleId = FindingRuleIds.ControlFlowRiskIntegerQuotientComparedWithFractionRuleId;
    public const string ControlFlowRiskFormatReturnsNullRuleId = FindingRuleIds.ControlFlowRiskFormatReturnsNullRuleId;
    public const string ControlFlowRiskHexTextTruncatedRuleId = FindingRuleIds.ControlFlowRiskHexTextTruncatedRuleId;
    public const string ControlFlowRiskOpaqueBytesCastToTextRuleId = FindingRuleIds.ControlFlowRiskOpaqueBytesCastToTextRuleId;
    public const string ControlFlowRiskScopeIdentityAfterInsertWithoutIdentityRuleId = FindingRuleIds.ControlFlowRiskScopeIdentityAfterInsertWithoutIdentityRuleId;
    public const string ControlFlowRiskMoneyMultiplicationRoundedRuleId = FindingRuleIds.ControlFlowRiskMoneyMultiplicationRoundedRuleId;
    public const string ControlFlowRiskStringBuiltinNullForLiteralRuleId = FindingRuleIds.ControlFlowRiskStringBuiltinNullForLiteralRuleId;
    public const string ControlFlowRiskRandSequentialSeedRuleId = FindingRuleIds.ControlFlowRiskRandSequentialSeedRuleId;
    public const string ControlFlowRiskHashBytesUnknownAlgorithmRuleId = FindingRuleIds.ControlFlowRiskHashBytesUnknownAlgorithmRuleId;
    public const string ControlFlowRiskUnistrOutOfRangeCodePointRuleId = FindingRuleIds.ControlFlowRiskUnistrOutOfRangeCodePointRuleId;
    public const string ControlFlowRiskProcOutputKeywordOmittedRuleId = FindingRuleIds.ControlFlowRiskProcOutputKeywordOmittedRuleId;
    public const string ControlFlowRiskColumnsUpdatedByteOrderRuleId = FindingRuleIds.ControlFlowRiskColumnsUpdatedByteOrderRuleId;
    public const string ControlFlowRiskCryptoFunctionNullOverwritesColumnRuleId = FindingRuleIds.ControlFlowRiskCryptoFunctionNullOverwritesColumnRuleId;
    public const string ControlFlowRiskEomonthNullMonthAsZeroRuleId = FindingRuleIds.ControlFlowRiskEomonthNullMonthAsZeroRuleId;
    public const string ControlFlowRiskDecompressEmptyBinaryNoErrorRuleId = FindingRuleIds.ControlFlowRiskDecompressEmptyBinaryNoErrorRuleId;
    public const string ControlFlowRiskStuffNullReplacementDeletesCharsRuleId = FindingRuleIds.ControlFlowRiskStuffNullReplacementDeletesCharsRuleId;
    public const string ControlFlowRiskRoundNullFunctionIgnoredRuleId = FindingRuleIds.ControlFlowRiskRoundNullFunctionIgnoredRuleId;
    public const string ControlFlowRiskDateTimeFromPartsMsRoundingRuleId = FindingRuleIds.ControlFlowRiskDateTimeFromPartsMsRoundingRuleId;
    public const string ControlFlowRiskTryParseIntAcceptsZeroFractionRuleId = FindingRuleIds.ControlFlowRiskTryParseIntAcceptsZeroFractionRuleId;
    public const string ControlFlowRiskStrOutOfRangeReturnsNullRuleId = FindingRuleIds.ControlFlowRiskStrOutOfRangeReturnsNullRuleId;
    public const string ControlFlowRiskQuotenameInvalidQuoteReturnsNullRuleId = FindingRuleIds.ControlFlowRiskQuotenameInvalidQuoteReturnsNullRuleId;
    public const string ControlFlowRiskChangeTrackingMaskNullArgsRuleId = FindingRuleIds.ControlFlowRiskChangeTrackingMaskNullArgsRuleId;
    public const string ControlFlowRiskVerifySignedNullReturnsZeroRuleId = FindingRuleIds.ControlFlowRiskVerifySignedNullReturnsZeroRuleId;
    public const string ControlFlowRiskTextvalidNullReturnsZeroRuleId = FindingRuleIds.ControlFlowRiskTextvalidNullReturnsZeroRuleId;
    public const string ControlFlowRiskTryParseFloatRejectsThousandsRuleId = FindingRuleIds.ControlFlowRiskTryParseFloatRejectsThousandsRuleId;
    public const string ControlFlowRiskTryParseTimeOnlyDefaultsTodayRuleId = FindingRuleIds.ControlFlowRiskTryParseTimeOnlyDefaultsTodayRuleId;
    public const string ControlFlowRiskForXmlMissingTypeRuleId = FindingRuleIds.ControlFlowRiskForXmlMissingTypeRuleId;
    public const string ControlFlowRiskReverseSplitsSurrogatesRuleId = FindingRuleIds.ControlFlowRiskReverseSplitsSurrogatesRuleId;
    public const string ControlFlowRiskMoneyLiteralRoundingRuleId = FindingRuleIds.ControlFlowRiskMoneyLiteralRoundingRuleId;
    public const string ControlFlowRiskRaiserrorLowSeverityLeavesErrorZeroRuleId = FindingRuleIds.ControlFlowRiskRaiserrorLowSeverityLeavesErrorZeroRuleId;
    public const string NonUniqueUpdateSourceRuleId = FindingRuleIds.NonUniqueUpdateSourceRuleId;
    public const string CheckConstraintPredicateContradictionIntervalRuleId = FindingRuleIds.CheckConstraintPredicateContradictionIntervalRuleId;
    public const string NotNullPredicateContradictionRuleId = FindingRuleIds.NotNullPredicateContradictionRuleId;
    public static string CheckConstraintPredicateContradictionRuleId(CheckConstraintPredicateContradictionKind kind) => FindingRuleIds.CheckConstraintPredicateContradictionRuleId(kind);
    public const string ForcedSerialTableVariableModificationRuleId = FindingRuleIds.ForcedSerialTableVariableModificationRuleId;
    public const string ForcedSerialOutputReturnedToClientRuleId = FindingRuleIds.ForcedSerialOutputReturnedToClientRuleId;
    public const string ForcedSerialInsertBelowParallelInsertLevelRuleId = FindingRuleIds.ForcedSerialInsertBelowParallelInsertLevelRuleId;
    public const string ForcedSerialIdentityIntoSerialInsertRuleId = FindingRuleIds.ForcedSerialIdentityIntoSerialInsertRuleId;
    public const string ForcedSerialUpdatingWritebackVariableRuleId = FindingRuleIds.ForcedSerialUpdatingWritebackVariableRuleId;
    public const string ForcedSerialFastForwardCursorRuleId =FindingRuleIds.ForcedSerialFastForwardCursorRuleId;
    public const string ForcedSerialDynamicCursorRuleId = FindingRuleIds.ForcedSerialDynamicCursorRuleId;
    public const string ForcedSerialNonParallelizableIntrinsicRuleId = FindingRuleIds.ForcedSerialNonParallelizableIntrinsicRuleId;
    public const string UntrustedCheckConstraintRuleId = FindingRuleIds.UntrustedCheckConstraintRuleId;
    public const string UntrustedForeignKeyRuleId = FindingRuleIds.UntrustedForeignKeyRuleId;
    public const string MultiReferencedCteRuleId = FindingRuleIds.MultiReferencedCteRuleId;
    public const string PartialCompositeForeignKeyJoinRuleId = FindingRuleIds.PartialCompositeForeignKeyJoinRuleId;
    public const string OuterJoinPredicateCollapseRuleId = FindingRuleIds.OuterJoinPredicateCollapseRuleId;
    public const string OrAcrossColumnsWithOuterReferenceRuleId = FindingRuleIds.OrAcrossColumnsWithOuterReferenceRuleId;
    public const string WindowPartitionVariableBelowCompat160RuleId = FindingRuleIds.WindowPartitionVariableBelowCompat160RuleId;
    public const string ConcatenatedValueInConstantSqlRuleId = FindingRuleIds.ConcatenatedValueInConstantSqlRuleId;
    public const string ExecStringConcatenatesParameterizableValueRuleId = FindingRuleIds.ExecStringConcatenatesParameterizableValueRuleId;
    public const string TempTableExecShapeColumnTypeMismatchRuleId = FindingRuleIds.TempTableExecShapeColumnTypeMismatchRuleId;
    public const string ExecResultSetsShapeColumnTypeMismatchRuleId = FindingRuleIds.ExecResultSetsShapeColumnTypeMismatchRuleId;
    public const string SelfReferencingDmlRuleId = FindingRuleIds.SelfReferencingDmlRuleId;
    public const string TemporalTableHistoryIndexGapRuleId = FindingRuleIds.TemporalTableHistoryIndexGapRuleId;
    public const string CheckConstraintNullNotHandledRuleId = FindingRuleIds.CheckConstraintNullNotHandledRuleId;
    public const string StaleSelectStarViewRuleId = FindingRuleIds.StaleSelectStarViewRuleId;
    public const string BareTopNoOrderByRuleId = FindingRuleIds.BareTopNoOrderByRuleId;
    public const string VariableAccumulationOrderByExpressionRuleId = FindingRuleIds.VariableAccumulationOrderByExpressionRuleId;
    public const string OrderByCollationTertiaryKeyRuleId = FindingRuleIds.OrderByCollationTertiaryKeyRuleId;
    public const string StringAggMissingOrderRuleId = FindingRuleIds.StringAggMissingOrderRuleId;
    public const string ForXmlPathMissingOrderRuleId = FindingRuleIds.ForXmlPathMissingOrderRuleId;
    public const string ForXmlAutoMissingOrderRuleId = FindingRuleIds.ForXmlAutoMissingOrderRuleId;
    public const string ModuleIgnoredSetOptionRuleId = FindingRuleIds.ModuleIgnoredSetOptionRuleId;
    public const string JsonArrayAggMissingOrderRuleId = FindingRuleIds.JsonArrayAggMissingOrderRuleId;
    public const string JsonObjectDuplicateKeyRuleId = FindingRuleIds.JsonObjectDuplicateKeyRuleId;
    public const string JsonPathCaseCollisionRuleId = FindingRuleIds.JsonPathCaseCollisionRuleId;
    public const string JsonObjectKeyNotSupportedRuleId = FindingRuleIds.JsonObjectKeyNotSupportedRuleId;
    public const string JsonReturningFloatRoundedRuleId = FindingRuleIds.JsonReturningFloatRoundedRuleId;
    public const string EditDistanceCappedComparisonRuleId = FindingRuleIds.EditDistanceCappedComparisonRuleId;
    public const string EditDistanceMultiByteVarcharRuleId = FindingRuleIds.EditDistanceMultiByteVarcharRuleId;
    public const string UnistrUnpairedSurrogateRuleId = FindingRuleIds.UnistrUnpairedSurrogateRuleId;
    public const string RegexpReplaceDollarBackreferenceRuleId = FindingRuleIds.RegexpReplaceDollarBackreferenceRuleId;
    public const string RegexpReplaceMissingGroupRuleId = FindingRuleIds.RegexpReplaceMissingGroupRuleId;
    public const string RegexpDefaultCaseSensitiveOnCiColumnRuleId = FindingRuleIds.RegexpDefaultCaseSensitiveOnCiColumnRuleId;
    public const string WeightlessLiteralRuleId = FindingRuleIds.WeightlessLiteralRuleId;
    public const string RegexpAccentInsensitiveColumnRuleId = FindingRuleIds.RegexpAccentInsensitiveColumnRuleId;
    public const string StringConcatNullRuleId = FindingRuleIds.StringConcatNullRuleId;
    public const string SecurityPredicateIndexRuleId = FindingRuleIds.SecurityPredicateIndexRuleId;
    public static string WindowFrameRuleId(WindowFrameFindingKind kind) => FindingRuleIds.WindowFrameRuleId(kind);
    public static string BoundedStringBuiltinTruncationRuleId(BoundedStringBuiltinTruncationFindingKind kind) => FindingRuleIds.BoundedStringBuiltinTruncationRuleId(kind);
    public static string TransactionHygieneRuleId(TransactionHygieneFindingKind kind) => FindingRuleIds.TransactionHygieneRuleId(kind);
    public const string OutputParameterRuleId = FindingRuleIds.OutputParameterRuleId;
    public const string CompositeIndexLeadingColumnRuleId = FindingRuleIds.CompositeIndexLeadingColumnRuleId;
    public const string HashIndexKeyPartlyBoundRuleId = FindingRuleIds.HashIndexKeyPartlyBoundRuleId;
    public const string LaterKeyPredicatesResidualRuleId = FindingRuleIds.LaterKeyPredicatesResidualRuleId;
    public const string MissingStatisticsRuleId = FindingRuleIds.MissingStatisticsRuleId;
    public static string IndexHintRuleId(IndexHintFindingKind kind) => FindingRuleIds.IndexHintRuleId(kind);
    public const string DateFirstDependentWeekFunctionRuleId = FindingRuleIds.DateFirstDependentWeekFunctionRuleId;
    public const string AmbiguousDateLiteralConversionRuleId = FindingRuleIds.AmbiguousDateLiteralConversionRuleId;
    public static string CartesianJoinRuleId(CartesianJoinKind kind) => FindingRuleIds.CartesianJoinRuleId(kind);
    public const string TruncateSwallowedRuleId = FindingRuleIds.TruncateSwallowedRuleId;
    public static string DatabaseConfigurationRuleId(DatabaseConfigurationFindingKind kind) => FindingRuleIds.DatabaseConfigurationRuleId(kind);
    public static string UnindexedTempTableUsageRuleId(UnindexedTempTableUsageKind kind) => FindingRuleIds.UnindexedTempTableUsageRuleId(kind);
    public static string ViewOrderingRuleId(ViewOrderingFindingKind kind) => FindingRuleIds.ViewOrderingRuleId(kind);
    public static string IndexDesignRuleId(IndexDesignFindingKind kind) => FindingRuleIds.IndexDesignRuleId(kind);
    public static string ForcedParameterizationRuleId(ForcedParameterizationFindingKind kind) => FindingRuleIds.ForcedParameterizationRuleId(kind);
    public static string SetOptionRuleId(SetOptionFindingKind kind) => FindingRuleIds.SetOptionRuleId(kind);
    public static string UnparameterizedDynamicSqlRuleId(UnparameterizedDynamicSqlFindingKind kind) => FindingRuleIds.UnparameterizedDynamicSqlRuleId(kind);
    public static string TempTableExecShapeRuleId(TempTableExecShapeFindingKind kind) => FindingRuleIds.TempTableExecShapeRuleId(kind);
    public static string ExecResultSetsShapeRuleId(ExecResultSetsShapeFindingKind kind) => FindingRuleIds.ExecResultSetsShapeRuleId(kind);
    public static string ForcedSerialRuleId(ForcedSerialFindingKind kind) => FindingRuleIds.ForcedSerialRuleId(kind);
    public static string DeprecatedSyntaxRuleId(DeprecatedSyntaxFindingKind kind) => FindingRuleIds.DeprecatedSyntaxRuleId(kind);
    public static string ControlFlowRiskRuleId(ControlFlowRiskFindingKind kind) => FindingRuleIds.ControlFlowRiskRuleId(kind);
    public static string QueryAntiPatternRuleId(QueryAntiPatternFindingKind kind) => FindingRuleIds.QueryAntiPatternRuleId(kind);
    public static string IndexCoverageRuleId(IndexCoverageFindingKind kind) => FindingRuleIds.IndexCoverageRuleId(kind);
    public static string TriggerCorrectnessRuleId(TriggerCorrectnessFindingKind kind) => FindingRuleIds.TriggerCorrectnessRuleId(kind);
    public static string UntrustedConstraintRuleId(UntrustedConstraintFindingKind kind) => FindingRuleIds.UntrustedConstraintRuleId(kind);
    public static string CheckConstraintRuleId(CheckConstraintFindingKind kind) => FindingRuleIds.CheckConstraintRuleId(kind);
    public static string TvfFenceRuleId(TvfFenceFindingKind kind) => FindingRuleIds.TvfFenceRuleId(kind);
    public static string ScalarUdfRuleId(ScalarUdfFindingKind kind) => FindingRuleIds.ScalarUdfRuleId(kind);
    public static string WriteLossRuleId(WriteLossKind kind) => FindingRuleIds.WriteLossRuleId(kind);
    public static string Tier1RuleId(SargabilityFindingKind kind) => FindingRuleIds.Tier1RuleId(kind);
    public static string VerdictRuleId(Verdict verdict) => FindingRuleIds.VerdictRuleId(verdict);

    public const string MigrationPlanRegressionRuleId = "silentscan/migration/plan-regression";

    public static string RuleId(string baseRuleId, FindingConfidence confidence) => confidence switch
    {
        FindingConfidence.High => baseRuleId,
        FindingConfidence.Medium => $"{baseRuleId}/medium-confidence",
        FindingConfidence.Low => $"{baseRuleId}/low-confidence",
        _ => throw new ArgumentOutOfRangeException(nameof(confidence), confidence, "Unhandled FindingConfidence."),
    };

    private static readonly string[] ConfidenceSuffixes = ["/medium-confidence", "/low-confidence"];

    public static string BaseRuleId(string ruleId)
    {
        var suffix = ConfidenceSuffixes.FirstOrDefault(s => ruleId.EndsWith(s, StringComparison.Ordinal));
        return suffix is null ? ruleId : ruleId[..^suffix.Length];
    }

    public static IReadOnlyList<SarifRule> AllRules { get; } = BuildAllRules();

    private static IReadOnlyList<SarifRule> BuildAllRules()
    {
        var baseRules = RuleCatalog.BaseRules.Select(rule => Rule(rule.Id, rule.Rationale)).ToArray();

        var mediumVariants = baseRules
            .Select(rule => Rule(RuleId(rule.Id, FindingConfidence.Medium), $"(Medium confidence) {rule.ShortDescription.Text}"));
        var lowVariants = baseRules
            .Select(rule => Rule(RuleId(rule.Id, FindingConfidence.Low), $"(Low confidence) {rule.ShortDescription.Text}"));

        return [.. baseRules, .. mediumVariants, .. lowVariants, Rule(MigrationPlanRegressionRuleId, "Query plan cost regresses at the target compatibility level or cardinality estimator.")];
    }

    private static SarifRule Rule(string id, string description) => new(id, new SarifMessage(description), RuleDocSite.Url(id));
}
