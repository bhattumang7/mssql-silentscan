using System.Globalization;
using SilentScan.Core.Catalog;
using SilentScan.Core.Diagnostics;
using SilentScan.Core.Lineage;
using SilentScan.Core.Parsing;
using SilentScan.Core.Predicates;
using SilentScan.Core.Rules;
using SilentScan.Core.Reporting.Sarif;
using SilentScan.Core.TypeInference;

namespace SilentScan.Core.Reporting.Readable;

public static class ReadableScanReportWriter
{
    public const string SummaryHeading = "Summary";

    public const string SummaryWhatHeader = "What";

    private const string WhereHeader = "Where";

    private const string ColumnHeader = "Column";

    private const string ModuleHeader = "Module";

    private const string IndexedHeader = "Indexed";

    private const string DetailHeader = "Detail";

    private const string ConstraintHeader = "Constraint";

    private const string OperatorHeader = "Operator";

    private const string ParameterHeader = "Parameter";

    private const string TableHeader = "Table";

    private const string IndexHeader = "Index";

    private const string FunctionHeader = "Function";

    private const string SourceHeader = "Source";

    private const string ObjectHeader = "Object";

    private const string TargetHeader = "Target";

    private const string CalleeHeader = "Callee";

    private const string CallerTypeHeader = "Caller type";

    private const string CallerSideExpressionHeader = "Caller-side expression";

    private const string UnknownDisplay = "unknown";

    private const string DatabaseConfigurationRuleId = "DatabaseConfigurationScanner";

    private const string DynamicSqlRuleId = "DynamicSqlScanner";

    private const string TempTableExecShapeRuleId = "TempTableExecShapeScanner";

    private const string ExecResultSetsShapeRuleId = "ExecResultSetsShapeScanner";

    public static string Write(ScanReport report, string title, ReadableStyle style, string? pathBase = null, ReadableVerbosity verbosity = ReadableVerbosity.Brief) =>
        ReadableDocumentRenderer.Render(BuildDocument(report, title, pathBase, verbosity), style);

    public static ReadableDocument BuildDocument(ScanReport report, string title, string? pathBase = null, ReadableVerbosity verbosity = ReadableVerbosity.Brief)
    {
        List<ReadableBlock> blocks = [new ReadableBlock.Heading(1, title)];
        blocks.AddRange(BuildSections(report, 2, pathBase, verbosity));
        return new ReadableDocument(blocks);
    }

    public static IReadOnlyList<ReadableBlock> BuildSections(ScanReport report, int headingLevel, string? pathBase = null, ReadableVerbosity verbosity = ReadableVerbosity.Brief)
    {
        ArgumentNullException.ThrowIfNull(report);

        var blocks = new List<ReadableBlock>();
        blocks.AddRange(Summary(report, headingLevel));
        blocks.AddRange(TypedSection(
            report, Verdict.ScanForced, headingLevel, pathBase,
            "Implicit conversions that force a scan",
            "The column side of these comparisons is converted, not the value side, so no index on the column can be seeked - the engine reads every row and converts it before it can compare. These are the findings this tool exists to find; the ones on an indexed column, inherited through a view layer, are listed first."));
        blocks.AddRange(TypedSection(
            report, Verdict.RangeSeek, headingLevel, pathBase,
            "Implicit conversions that degrade the seek",
            "The column still converts, but under a Windows collation the engine can bound the search with GetRangeThroughConvert - cheaper than the scan above, dearer than the seek the column would have had with matching types."));
        blocks.AddRange(ExpressionDerived(report, headingLevel, pathBase));
        blocks.AddRange(WriteLoss(report, headingLevel, pathBase));
        blocks.AddRange(Tier1(report, headingLevel, pathBase));
        blocks.AddRange(TvfFence(report, headingLevel, pathBase));
        blocks.AddRange(ScalarUdf(report, headingLevel, pathBase));
        blocks.AddRange(AnsiPaddingOffColumn(report, headingLevel, pathBase));
        blocks.AddRange(ProcCallArgumentMismatch(report, headingLevel, pathBase));
        blocks.AddRange(TvfCallArgumentMismatch(report, headingLevel, pathBase));
        blocks.AddRange(ProcCallTableValuedArgumentMismatch(report, headingLevel, pathBase));
        blocks.AddRange(SpExecuteSqlParameterMismatch(report, headingLevel, pathBase));
        blocks.AddRange(TemporalBoundary(report, headingLevel, pathBase));
        blocks.AddRange(MaxTypedColumn(report, headingLevel, pathBase));
        blocks.AddRange(MemoryOptimizedSchemaOnlyDurability(report, headingLevel, pathBase));
        blocks.AddRange(UnderLengthParameter(report, headingLevel, pathBase));
        blocks.AddRange(AnsiPaddingMismatch(report, headingLevel, pathBase));
        blocks.AddRange(CatchAllPredicate(report, headingLevel, pathBase));
        blocks.AddRange(LocalVariablePredicate(report, headingLevel, pathBase));
        blocks.AddRange(FilteredIndexParameterMismatch(report, headingLevel, pathBase));
        blocks.AddRange(NotInNullableSubquery(report, headingLevel, pathBase));
        blocks.AddRange(NonUniqueUpdateSource(report, headingLevel, pathBase));
        blocks.AddRange(CheckConstraintPredicateContradiction(report, headingLevel, pathBase));
        blocks.AddRange(ForcedSerial(report, headingLevel, pathBase));
        blocks.AddRange(UntrustedConstraint(report, headingLevel, pathBase));
        blocks.AddRange(MultiReferencedCte(report, headingLevel, pathBase));
        blocks.AddRange(PartialCompositeForeignKeyJoin(report, headingLevel, pathBase));
        blocks.AddRange(OuterJoinPredicateCollapse(report, headingLevel, pathBase));
        blocks.AddRange(OrAcrossColumns(report, headingLevel, pathBase));
        blocks.AddRange(WindowPartitionVariable(report, headingLevel, pathBase));
        blocks.AddRange(SetOption(report, headingLevel, pathBase));
        blocks.AddRange(UnparameterizedDynamicSql(report, headingLevel, pathBase));
        blocks.AddRange(TempTableExecShape(report, headingLevel, pathBase));
        blocks.AddRange(ExecResultSetsShape(report, headingLevel, pathBase));
        blocks.AddRange(SelfReferencingDml(report, headingLevel, pathBase));
        blocks.AddRange(TemporalTableHistoryIndexGap(report, headingLevel, pathBase));
        blocks.AddRange(WindowFrame(report, headingLevel, pathBase));
        blocks.AddRange(BoundedStringBuiltinTruncation(report, headingLevel, pathBase));
        blocks.AddRange(ViewOrdering(report, headingLevel, pathBase));
        blocks.AddRange(TransactionHygiene(report, headingLevel, pathBase));
        blocks.AddRange(CompositeIndexLeadingColumn(report, headingLevel, pathBase));
        blocks.AddRange(LaterKeyPredicatesResidual(report, headingLevel, pathBase));
        blocks.AddRange(MissingStatistics(report, headingLevel, pathBase));
        blocks.AddRange(IndexHint(report, headingLevel, pathBase));
        blocks.AddRange(AmbiguousDateLiteralConversion(report, headingLevel, pathBase));
        blocks.AddRange(DateFirstDependentWeekFunction(report, headingLevel, pathBase));
        blocks.AddRange(CartesianJoin(report, headingLevel, pathBase));
        blocks.AddRange(TruncateSwallowed(report, headingLevel, pathBase));
        blocks.AddRange(UnindexedTempTableUsage(report, headingLevel, pathBase));
        blocks.AddRange(OutputParameter(report, headingLevel, pathBase));
        blocks.AddRange(DatabaseConfiguration(report, headingLevel));
        blocks.AddRange(ParameterReassignmentPredicate(report, headingLevel, pathBase));
        blocks.AddRange(DeprecatedSyntax(report, headingLevel, pathBase));
        blocks.AddRange(ControlFlowRisk(report, headingLevel, pathBase));
        blocks.AddRange(IndexDesign(report, headingLevel, pathBase));
        blocks.AddRange(ForcedParameterization(report, headingLevel, pathBase));
        blocks.AddRange(FloatEquality(report, headingLevel, pathBase));
        blocks.AddRange(ExactApproximateComparison(report, headingLevel, pathBase));
        blocks.AddRange(DateTimeEquality(report, headingLevel, pathBase));
        blocks.AddRange(LevelSemantics(report, headingLevel, pathBase));
        blocks.AddRange(CompatibilityPerformance(report, headingLevel, pathBase));
        blocks.AddRange(FloatOrderDependentAggregate(report, headingLevel, pathBase));
        blocks.AddRange(IsNullReplacementValueTruncation(report, headingLevel, pathBase));
        blocks.AddRange(DynamicDataMasking(report, headingLevel, pathBase));
        blocks.AddRange(QueryAntiPattern(report, headingLevel, pathBase));
        blocks.AddRange(IndexCoverage(report, headingLevel, pathBase));
        blocks.AddRange(TriggerCorrectness(report, headingLevel, pathBase));
        blocks.AddRange(CheckConstraint(report, headingLevel, pathBase));
        blocks.AddRange(StaleSelectStarView(report, headingLevel, pathBase));
        blocks.AddRange(BareTopNoOrderBy(report, headingLevel, pathBase));
        blocks.AddRange(OrderByCollationTertiaryKey(report, headingLevel, pathBase));
        blocks.AddRange(VariableAccumulationOrderByExpression(report, headingLevel, pathBase));
        blocks.AddRange(StringAggMissingOrder(report, headingLevel, pathBase));
        blocks.AddRange(ForXmlPathMissingOrder(report, headingLevel, pathBase));
        blocks.AddRange(ForXmlAutoMissingOrder(report, headingLevel, pathBase));
        blocks.AddRange(ModuleIgnoredSetOption(report, headingLevel, pathBase));
        blocks.AddRange(JsonArrayAggMissingOrder(report, headingLevel, pathBase));
        blocks.AddRange(JsonObjectDuplicateKey(report, headingLevel, pathBase));
        blocks.AddRange(JsonPathCaseCollision(report, headingLevel, pathBase));
        blocks.AddRange(JsonObjectKeyNotSupported(report, headingLevel, pathBase));
        blocks.AddRange(JsonReturningFloatRounded(report, headingLevel, pathBase));
        blocks.AddRange(EditDistanceCappedComparison(report, headingLevel, pathBase));
        blocks.AddRange(EditDistanceMultiByteVarchar(report, headingLevel, pathBase));
        blocks.AddRange(UnistrUnpairedSurrogate(report, headingLevel, pathBase));
        blocks.AddRange(RegexpReplaceDollarBackreference(report, headingLevel, pathBase));
        blocks.AddRange(RegexpDefaultCaseSensitiveOnCiColumn(report, headingLevel, pathBase));
        blocks.AddRange(RegexpAccentInsensitiveColumn(report, headingLevel, pathBase));
        blocks.AddRange(WeightlessLiteral(report, headingLevel, pathBase));
        blocks.AddRange(StringConcatNull(report, headingLevel, pathBase));
        blocks.AddRange(SecurityPredicateIndex(report, headingLevel, pathBase));
        blocks.AddRange(DynamicSql(report, headingLevel, pathBase, verbosity));
        blocks.AddRange(ParseFailures(report, headingLevel, pathBase, verbosity));
        blocks.AddRange(UnanalyzedObjects(report, headingLevel, pathBase, verbosity));
        blocks.AddRange(SkippedConstructs(report, headingLevel));

        return blocks;
    }

    private static ReadableBlock.Paragraph BriefPointer(int count, string noun) =>
        new($"{Count(count, noun)} - not listed individually here; re-run with --verbosity full to see each one.");

    private static IEnumerable<ReadableBlock> Summary(ScanReport report, int level)
    {
        var health = report.ParseHealth;
        var summary = report.TypedPredicateSummary;

        yield return new ReadableBlock.Heading(level, SummaryHeading);

        var parsed = health.TotalFiles - health.FilesWithErrors;
        yield return new ReadableBlock.Paragraph(
            $"{Count(health.TotalFiles, "file")} scanned, {parsed} parsed cleanly ({Percent(health.ParseSuccessRate)}).");

        var counts = new List<IReadOnlyList<string>>();
        AddCount(counts, "Implicit conversions forcing a scan", summary.ScanForcedCount, summary.DistinctScanForcedCount);
        AddCount(counts, "Implicit conversions degrading the seek", summary.RangeSeekCount, summary.DistinctRangeSeekCount);
        AddCount(counts, "Expression-derived columns in predicates", report.Find<ExpressionDerivedFinding>(nameof(TypedPredicateExtractor)).Count);
        AddCount(counts, "Assignments risking silent data loss", report.Find<WriteLossFinding>(nameof(TypedPredicateExtractor)).Count);
        AddCount(counts, "Non-sargable predicate patterns", report.Find<SargabilityFinding>(nameof(NonSargablePredicateScanner)).Count);
        AddCount(counts, "Multi-statement/CLR TVF references acting as optimization fences", report.Find<TvfFenceFinding>(nameof(TvfFenceScanner)).Count);
        AddCount(counts, "Scalar UDF calls (per-row cost, non-sargable when predicate-context)", report.Find<ScalarUdfFinding>(nameof(ScalarUdfScanner)).Count);
        AddCount(counts, "Columns with ANSI_PADDING OFF in their own catalog state", report.Find<AnsiPaddingOffColumnFinding>(nameof(AnsiPaddingOffColumnScanner)).Count);
        AddCount(counts, "EXEC call-site arguments risking silent data loss at the parameter boundary", report.Find<ProcCallArgumentMismatchFinding>(nameof(ProcCallArgumentMismatchScanner)).Count);
        AddCount(counts, "Function call-site arguments risking silent data loss at the parameter boundary", report.Find<TvfCallArgumentMismatchFinding>(nameof(TvfCallArgumentMismatchScanner)).Count);
        AddCount(counts, "EXEC call-site table-valued parameter columns risking silent data loss when their caller-side table variable was populated", report.Find<ProcCallTableValuedArgumentMismatchFinding>(nameof(ProcCallTableValuedArgumentMismatchScanner)).Count);
        AddCount(counts, "sp_executesql call-site arguments risking silent data loss against their own declared parameter type", report.Find<SpExecuteSqlParameterMismatchFinding>(nameof(SpExecuteSqlParameterMismatchScanner)).Count);
        AddCount(counts, "Date ranges whose upper bound silently excludes part of the last period", report.Find<TemporalBoundaryPrecisionFinding>(nameof(NonSargablePredicateScanner)).Count);
        AddCount(counts, "MAX-typed/json columns (can never be an index key)", report.Find<MaxTypedColumnFinding>(nameof(MaxTypedColumnScanner)).Count(f => f.Kind == NonIndexableColumnFindingKind.MaxLength));
        AddCount(counts, "Memory-optimized table declared SCHEMA_ONLY durability (data lost on restart)", report.Find<MemoryOptimizedSchemaOnlyDurabilityFinding>(nameof(MemoryOptimizedSchemaOnlyDurabilityScanner)).Count);
        AddCount(counts, "Predicates comparing a column against an under-length parameter/variable", report.Find<UnderLengthParameterFinding>(nameof(TypedPredicateExtractor)).Count);
        AddCount(counts, "LIKE predicates that can never match a non-ANSI-padded column", report.Find<AnsiPaddingMismatchFinding>(nameof(TypedPredicateExtractor)).Count);
        AddCount(counts, "Catch-all / kitchen-sink optional-filter predicates", report.Find<CatchAllPredicateFinding>(nameof(CatchAllPredicateScanner)).Count);
        AddCount(counts, "Predicates against a local variable (cardinality-estimate risk only)", report.Find<LocalVariablePredicateFinding>(nameof(TypedPredicateExtractor)).Count);
        AddCount(counts, "Filtered index matched only against a literal, query uses a parameter/variable", report.Find<FilteredIndexParameterMismatchFinding>(nameof(TypedPredicateExtractor)).Count);
        AddCount(counts, "Predicates against a reassigned formal parameter (sniffing defeated)", report.Find<ParameterReassignmentPredicateFinding>(nameof(ParameterReassignmentPredicateScanner)).Count);
        AddCount(counts, "Comparisons to NULL that never match", report.Find<DeprecatedSyntaxFinding>(nameof(DeprecatedSyntaxScanner)).Count);
        AddCount(counts, "Cursor and control-flow risks", report.Find<ControlFlowRiskFinding>(nameof(ControlFlowRiskScanner)).Count);
        AddCount(counts, "Physical/schema index design (heap/clustered-key quality)", report.Find<IndexDesignFinding>(nameof(IndexDesignScanner)).Count);
        AddCount(counts, "Dynamic SQL values forced parameterization leaves in place", report.Find<ForcedParameterizationFinding>(nameof(ForcedParameterizationScanner)).Count);
        AddCount(counts, "Float/real equality predicates", report.Find<FloatEqualityFinding>(nameof(FloatEqualityPredicateScanner)).Count);
        AddCount(counts, "Exact numeric columns compared with float/real columns", report.Find<ExactApproximateComparisonFinding>(nameof(ExactApproximateComparisonScanner)).Count);
        AddCount(counts, "DATETIME values compared with finer types", report.Find<DateTimeEqualityFinding>(nameof(DateTimeEqualityScanner)).Count);
        AddCount(counts, "Conversions and arithmetic whose result depends on the database compatibility level", report.Find<LevelSemanticsFinding>(nameof(LevelSemanticsScanner)).Count);
        AddCount(counts, "Plan-shape and estimate behaviours gated by compatibility level", report.Find<CompatibilityPerformanceFinding>(nameof(CompatibilityPerformanceScanner)).Count);
        AddCount(counts, "Float/real columns in order-dependent aggregates", report.Find<FloatOrderDependentAggregateFinding>(nameof(FloatOrderDependentAggregateScanner)).Count);
        AddCount(counts, "ISNULL replacement value silently narrowed to check-expression type", report.Find<IsNullReplacementValueTruncationFinding>(nameof(IsNullReplacementValueTruncationScanner)).Count);
        AddCount(counts, "Dynamic Data Masking silently defeated", report.Find<DynamicDataMaskingFinding>(nameof(DynamicDataMaskingScanner)).Count);
        AddCount(counts, "Query anti-patterns", report.Find<QueryAntiPatternFinding>(nameof(QueryAntiPatternScanner)).Count);
        AddCount(counts, "Index-coverage shapes", report.Find<IndexCoverageFinding>(nameof(IndexCoverageScanner)).Count);
        AddCount(counts, "Trigger correctness", report.Find<TriggerCorrectnessFinding>(nameof(TriggerCorrectnessScanner)).Count);
        AddCount(counts, "CHECK constraint text correctness (NULL handling, IDENTITY-column placement)", report.Find<CheckConstraintFinding>(nameof(CheckConstraintScanner)).Count);
        AddCount(counts, "SELECT * view stale against base table's current shape", report.Find<StaleSelectStarViewFinding>(nameof(StaleSelectStarViewScanner)).Count);
        AddCount(counts, "Bare TOP with no ORDER BY", report.Find<BareTopNoOrderByFinding>(nameof(BareTopNoOrderByScanner)).Count);
        AddCount(counts, "ORDER BY on a SQL collation that adds a tertiary sort key", report.Find<OrderByCollationTertiaryKeyFinding>(nameof(OrderByCollationTertiaryKeyScanner)).Count);
        AddCount(counts, "Variable accumulation ordered by an expression", report.Find<VariableAccumulationOrderByExpressionFinding>(nameof(VariableAccumulationOrderByExpressionScanner)).Count);
        AddCount(counts, "STRING_AGG with no WITHIN GROUP (ORDER BY ...)", report.Find<StringAggMissingOrderFinding>(nameof(StringAggMissingOrderScanner)).Count);
        AddCount(counts, "FOR XML PATH concatenation with no ORDER BY", report.Find<ForXmlPathMissingOrderFinding>(nameof(ForXmlPathMissingOrderScanner)).Count);
        AddCount(counts, "FOR XML AUTO with no ORDER BY", report.Find<ForXmlAutoMissingOrderFinding>(nameof(ForXmlAutoMissingOrderScanner)).Count);
        AddCount(counts, "SET ANSI_NULLS / QUOTED_IDENTIFIER ignored inside module", report.Find<ModuleIgnoredSetOptionFinding>(nameof(ModuleIgnoredSetOptionScanner)).Count);
        AddCount(counts, "JSON_ARRAYAGG with no ORDER BY", report.Find<JsonArrayAggMissingOrderFinding>(nameof(JsonArrayAggMissingOrderScanner)).Count);
        AddCount(counts, "JSON_OBJECT with a repeated literal key", report.Find<JsonObjectDuplicateKeyFinding>(nameof(JsonObjectDuplicateKeyScanner)).Count);
        AddCount(counts, "json paths differing only in letter case in one query", report.Find<JsonPathCaseCollisionFinding>(nameof(JsonPathCaseCollisionScanner)).Count);
        AddCount(counts, "JSON_OBJECT RETURNING json with an unsupported key type", report.Find<JsonObjectKeyNotSupportedFinding>(nameof(JsonObjectKeyNotSupportedScanner)).Count);
        AddCount(counts, "JSON constructor storing a float as numeric(38,10)", report.Find<JsonReturningFloatRoundedFinding>(nameof(JsonReturningFloatRoundedScanner)).Count);
        AddCount(counts, "EDIT_DISTANCE compared with a value above its own max_distance", report.Find<EditDistanceCappedComparisonFinding>(nameof(EditDistanceCappedComparisonScanner)).Count);
        AddCount(counts, "Edit distance or Jaro-Winkler scoring multi-byte varchar byte-wise", report.Find<EditDistanceMultiByteVarcharFinding>(nameof(EditDistanceMultiByteVarcharScanner)).Count);
        AddCount(counts, "UNISTR escape with an unpaired surrogate", report.Find<UnistrUnpairedSurrogateFinding>(nameof(UnistrUnpairedSurrogateScanner)).Count);
        AddCount(counts, "REGEXP_REPLACE backreference that does not substitute", report.Find<RegexpReplaceBackreferenceFinding>(nameof(RegexpReplaceBackreferenceScanner)).Count);
        AddCount(counts, "REGEXP_* call defaults to case-sensitive on a case-insensitive column", report.Find<RegexpDefaultCaseSensitiveOnCiColumnFinding>(nameof(RegexpDefaultCaseSensitiveOnCiColumnScanner)).Count);
        AddCount(counts, "REGEXP_* call on an accent-insensitive column has no accent-insensitive match mode", report.Find<RegexpAccentInsensitiveColumnFinding>(nameof(RegexpAccentInsensitiveColumnScanner)).Count);
        AddCount(counts, "Comparison literal made of characters with no collation weight", report.Find<WeightlessLiteralFinding>(nameof(WeightlessLiteralScanner)).Count);
        AddCount(counts, "+ concatenation of a nullable string column with no NULL guard", report.Find<StringConcatNullFinding>(nameof(StringConcatNullScanner)).Count);
        AddCount(counts, "RLS predicate with no supporting index", report.Find<SecurityPredicateIndexFinding>(nameof(SecurityPredicateIndexScanner)).Count);
        AddCount(counts, "NOT IN predicates over a nullable subquery column (correctness trap)", report.Find<NotInNullableSubqueryFinding>(nameof(NotInNullableSubqueryScanner)).Count);
        AddCount(counts, "UPDATE...FROM joins whose source carries no uniqueness guarantee", report.Find<NonUniqueUpdateSourceFinding>(nameof(NonUniqueUpdateSourceScanner)).Count);
        AddCount(counts, "Predicates provably contradicting a trusted CHECK constraint or NOT NULL fact", report.Find<CheckConstraintPredicateContradictionFinding>(nameof(CheckConstraintPredicateContradictionScanner)).Count);
        AddCount(counts, "Constructs that force a statement/query plan serial", report.Find<ForcedSerialFinding>(nameof(ForcedSerialScanner)).Count);
        AddCount(counts, "Untrusted FK/CHECK constraints", report.Find<UntrustedConstraintFinding>(nameof(UntrustedConstraintScanner)).Count);
        AddCount(counts, "CTEs referenced 2+ times downstream of their own WITH clause", report.Find<MultiReferencedCteFinding>(nameof(MultiReferencedCteScanner)).Count);
        AddCount(counts, "JOINs matching some but not all of a composite foreign key's columns", report.Find<PartialCompositeForeignKeyJoinFinding>(nameof(PartialCompositeForeignKeyJoinScanner)).Count);
        AddCount(counts, "OUTER JOIN predicates that silently collapse to an INNER JOIN", report.Find<OuterJoinPredicateCollapseFinding>(nameof(OuterJoinPredicateCollapseScanner)).Count);
        AddCount(counts, "SET options silently disabling a filtered index/indexed view the module touches", report.Find<SetOptionFinding>(nameof(SetOptionScanner)).Count);
        AddCount(counts, "Dynamic SQL call sites concatenating a changing value instead of parameterizing it", report.Find<UnparameterizedDynamicSqlFinding>(DynamicSqlRuleId).Count);
        AddCount(counts, "INSERT INTO #temp EXEC proc shape mismatches", report.Find<TempTableExecShapeFinding>(TempTableExecShapeRuleId).Count);
        AddCount(counts, "EXEC ... WITH RESULT SETS shape mismatches", report.Find<ExecResultSetsShapeFinding>(ExecResultSetsShapeRuleId).Count);
        AddCount(counts, "Self-referencing DML (Halloween Protection risk)", report.Find<SelfReferencingDmlFinding>(nameof(SelfReferencingDmlScanner)).Count);
        AddCount(counts, "Temporal table history-side index gaps", report.Find<TemporalTableHistoryIndexGapFinding>(nameof(TemporalTableHistoryIndexGapScanner)).Count);
        AddCount(counts, "Window-function frames that spool to tempdb", report.Find<WindowFrameFinding>(nameof(WindowFrameScanner)).Count);
        AddCount(counts, "REPLICATE/REPLACE/SPACE constant-provable result truncation", report.Find<BoundedStringBuiltinTruncationFinding>(nameof(BoundedStringBuiltinTruncationScanner)).Count);
        AddCount(counts, "View/inline TVF ordering not guaranteed", report.Find<ViewOrderingFinding>(nameof(ViewOrderingScanner)).Count);
        AddCount(counts, "ORs across different columns of one table with an outer reference", report.Find<OrAcrossColumnsFinding>(nameof(OrAcrossColumnsScanner)).Count);
        AddCount(counts, "Variable filters on a window PARTITION BY column below compatibility level 160", report.Find<WindowPartitionVariableFinding>(nameof(WindowPartitionVariableScanner)).Count);
        AddCount(counts, "Composite index leading-column violations", report.Find<CompositeIndexLeadingColumnFinding>(nameof(CompositeIndexLeadingColumnScanner)).Count);
        AddCount(counts, "Later key predicates that become residual", report.Find<LaterKeyPredicatesResidualFinding>(nameof(LaterKeyPredicatesResidualScanner)).Count);
        AddCount(counts, "Predicate columns with no applicable statistic and auto-create disabled", report.Find<MissingStatisticsFinding>(nameof(MissingStatisticsScanner)).Count);
        AddCount(counts, "INDEX hints naming a nonexistent or non-seekable index", report.Find<IndexHintFinding>(nameof(IndexHintScanner)).Count);
        AddCount(counts, "Week function that depends on the session DATEFIRST", report.Find<DateFirstDependentWeekFunctionFinding>(nameof(DateFirstDependentWeekFunctionScanner)).Count);
        AddCount(counts, "Ambiguous date literal cast/converted with no explicit style", report.Find<AmbiguousDateLiteralConversionFinding>(nameof(AmbiguousDateLiteralConversionScanner)).Count);
        AddCount(counts, "Cartesian and always-false joins", report.Find<CartesianJoinFinding>(nameof(CartesianJoinScanner)).Count);
        AddCount(counts, "TRUNCATE swallowed by an empty/non-rethrowing CATCH", report.Find<TruncateSwallowedFinding>(nameof(TruncateSwallowedScanner)).Count);
        AddCount(counts, "Unindexed SELECT INTO temp table usage", report.Find<UnindexedTempTableUsageFinding>(nameof(UnindexedTempTableUsageScanner)).Count);
        AddCount(counts, "Unassigned OUTPUT parameters", report.Find<OutputParameterFinding>(nameof(OutputParameterScanner)).Count);
        AddCount(counts, "Database-level configuration flags", report.Find<DatabaseConfigurationFinding>(DatabaseConfigurationRuleId).Count);
        AddCount(counts, "Comparisons that could not be classified", summary.UnknownCount);
        AddCount(counts, "Comparisons between genuinely incompatible types", summary.OperandClashCount);
        AddCount(counts, "Dynamic SQL call sites not statically analyzable", report.DynamicSqlSummary.UnanalyzableCount + report.DynamicSqlSummary.InnerParseFailedCount);
        AddCount(counts, "Dynamic SQL call sites partially analyzed (a fragment was elided)", report.DynamicSqlSummary.PartiallyAnalyzedCount);
        AddCount(counts, "Files that failed to parse", health.FilesWithErrors);
        AddCount(counts, "Constructs skipped as out of scope", report.SkippedConstructSummary.TotalCount);

        if (counts.Count == 0)
        {
            yield return new ReadableBlock.Paragraph("No findings.");
        }
        else
        {
            yield return new ReadableBlock.Table([SummaryWhatHeader, "Occurrences", "Distinct"], counts);
        }

        yield return new ReadableBlock.Paragraph(
            $"Base rate: {Count(summary.TotalClassified, "column comparison")} classified " +
            $"({summary.DistinctTotalClassified} distinct), of which {summary.SeekPreservedCount} keep their seek. " +
            "Seek-preserving comparisons are counted but not listed - there is nothing to act on.");
    }

    private static void AddCount(List<IReadOnlyList<string>> rows, string label, int occurrences, int? distinct = null)
    {
        if (occurrences == 0)
        {
            return;
        }

        rows.Add([
            label,
            occurrences.ToString(CultureInfo.InvariantCulture),
            distinct is { } d ? d.ToString(CultureInfo.InvariantCulture) : "-",
        ]);
    }

    private static IEnumerable<ReadableBlock> TypedSection(
        ScanReport report, Verdict verdict, int level, string? pathBase, string title, string explanation)
    {
        var findings = report.Find<TypedPredicateFinding>(nameof(TypedPredicateExtractor)).Where(f => f.Verdict == verdict).ToList();
        if (findings.Count == 0)
        {
            yield break;
        }

        yield return new ReadableBlock.Heading(level, $"{title} ({findings.Count})");
        yield return new ReadableBlock.Paragraph(explanation);

        yield return new ReadableBlock.Table(
            [WhereHeader, ColumnHeader, "Column type", "Compared with", IndexedHeader, "Introduced by"],
            [.. findings.Select(f => TypedRow(f, pathBase))]);
    }

    private static IReadOnlyList<string> TypedRow(TypedPredicateFinding finding, string? pathBase) =>
    [
        Where(finding.SourcePath, finding.Line, finding.DynamicSqlCallSite, pathBase, finding.Confidence),
        $"{finding.Column.TableQualifiedName}.{finding.Column.ColumnName}",
        DescribeType(finding.Column.Type),
        $"{finding.Operator} {DescribeOperand(finding.OtherOperand)}{(finding.UnknownReason is { } reason ? $" ({reason})" : string.Empty)}",
        DescribeIndexed(finding.Column),
        DescribeOrigin(finding.Column, pathBase),
    ];

    private static string DescribeIndexed(PredicateOperand.Column column) => column.Indexed switch
    {
        true => column.IndexName is { } indexName ? $"yes ({indexName})" : "yes",
        false => "no",
        null => "unresolved",
    };

    private static IEnumerable<ReadableBlock> ExpressionDerived(ScanReport report, int level, string? pathBase)
    {
        if (report.Find<ExpressionDerivedFinding>(nameof(TypedPredicateExtractor)).Count == 0)
        {
            yield break;
        }

        yield return new ReadableBlock.Heading(level, $"Expression-derived columns in predicates ({report.Find<ExpressionDerivedFinding>(nameof(TypedPredicateExtractor)).Count})");
        yield return new ReadableBlock.Paragraph(
            "By the time these columns reach the predicate they are the result of an expression a view or function computed, not a stored column. An index on whatever feeds them cannot be seeked through that expression. " +
            "The ones that DO have a real index sitting underneath the expression - the cases actually worth rewriting the predicate for - are listed first.");
        yield return new ReadableBlock.Paragraph(RuleDocSite.Url(SarifRuleCatalog.ExpressionDerivedRuleId));
        yield return new ReadableBlock.Table(
            [WhereHeader, ColumnHeader, "Computed by", "Underlying base columns"],
            [.. report.Find<ExpressionDerivedFinding>(nameof(TypedPredicateExtractor))
                .OrderByDescending(f => f.UnderlyingBaseColumns.Any(bc => bc.Indexed))
                .ThenBy(f => f.SourcePath, StringComparer.Ordinal)
                .ThenBy(f => f.Line)
                .Select(f => new List<string>
            {
                Where(f.SourcePath, f.Line, f.DynamicSqlCallSite, pathBase, f.Confidence),
                f.ColumnName,
                f.TransformationChain.Count == 0
                    ? UnknownDisplay
                    : string.Join(" <- ", f.TransformationChain.Select(site => DescribeTransformationSite(site, pathBase))),
                f.UnderlyingBaseColumns.Count == 0
                    ? "none traceable"
                    : string.Join(", ", f.UnderlyingBaseColumns.Select(bc => $"{bc.TableQualifiedName}.{bc.ColumnName}{(bc.Indexed ? " (indexed)" : string.Empty)}")),
            })]);
    }

    private static IEnumerable<ReadableBlock> WriteLoss(ScanReport report, int level, string? pathBase)
    {
        if (report.Find<WriteLossFinding>(nameof(TypedPredicateExtractor)).Count == 0)
        {
            yield break;
        }

        yield return new ReadableBlock.Heading(level, $"Assignments risking silent data loss ({report.Find<WriteLossFinding>(nameof(TypedPredicateExtractor)).Count})");
        yield return new ReadableBlock.Paragraph(
            "Each of these writes a value whose static type carries more information than its target can hold - T-SQL rounds, truncates, or replaces the value with no error raised, so nothing here shows up as a failed statement. A case T-SQL itself refuses to run (a too-long string, an overflowing integer) is not listed - those already fail loudly on their own.");
        foreach (var group in report.Find<WriteLossFinding>(nameof(TypedPredicateExtractor)).GroupBy(f => f.Kind).OrderBy(g => g.Key))
        {
            var ordered = group.ToList();
            yield return new ReadableBlock.Heading(level + 1, $"{HumanizeKindName(group.Key.ToString())} ({ordered.Count})");
            yield return new ReadableBlock.Paragraph(RuleDocSite.Url(SarifRuleCatalog.WriteLossRuleId(group.Key)));
            yield return new ReadableBlock.Table(
                [WhereHeader, ColumnHeader, "Target type", "Source type", "Risk"],
                [.. ordered.Select(f => new List<string>
                {
                    Where(f.SourcePath, f.Line, f.DynamicSqlCallSite, pathBase, f.Confidence),
                    f.TableQualifiedName is { } table ? $"{table}.{f.ColumnName}" : f.ColumnName,
                    f.TargetType.ToString(),
                    f.SourceType.ToString(),
                    WriteLossRiskText.Summary(f.Kind),
                })]);
        }
    }

    private static IEnumerable<ReadableBlock> Tier1(ScanReport report, int level, string? pathBase)
    {
        if (report.Find<SargabilityFinding>(nameof(NonSargablePredicateScanner)).Count == 0)
        {
            yield break;
        }

        yield return new ReadableBlock.Heading(level, $"Non-sargable predicate patterns ({report.Find<SargabilityFinding>(nameof(NonSargablePredicateScanner)).Count})");
        yield return new ReadableBlock.Paragraph(
            "These are visible in the SQL text alone, with no type information needed: the column is not left bare on its side of the comparison, so an index on it cannot be seeked. Ones on a column confirmed to be indexed come first within each pattern.");

        foreach (var group in report.Find<SargabilityFinding>(nameof(NonSargablePredicateScanner))
            .GroupBy(f => f.Kind)
            .OrderBy(g => g.Key))
        {
            var ordered = group
                .OrderByDescending(f => f.Indexed == true)
                .ThenBy(f => f.SourcePath, StringComparer.Ordinal)
                .ThenBy(f => f.Line)
                .ToList();

            yield return new ReadableBlock.Heading(level + 1, $"{Tier1Title(group.Key)} ({ordered.Count})");
            yield return new ReadableBlock.Paragraph(Tier1Explanation(group.Key));
            yield return new ReadableBlock.Paragraph(RuleDocSite.Url(SarifRuleCatalog.Tier1RuleId(group.Key)));
            yield return new ReadableBlock.Table(
                [WhereHeader, ColumnHeader, IndexedHeader, DetailHeader],
                [.. ordered.Select(f => new List<string>
                {
                    Where(f.SourcePath, f.Line, f.DynamicSqlCallSite, pathBase, f.Confidence),
                    f.TableQualifiedName is { } table ? $"{table}.{f.ColumnName}" : f.ColumnName,
                    f.Indexed switch { true => "yes", false => "no", null => "unresolved" },
                    f.Detail ?? "-",
                })]);
        }
    }

    private static string Tier1Title(SargabilityFindingKind kind) => kind switch
    {
        SargabilityFindingKind.FunctionWrappedColumn => "Column wrapped in a function",
        SargabilityFindingKind.CastOrConvertOnColumn => "CAST/CONVERT applied to the column",
        SargabilityFindingKind.ColumnArithmetic => "Arithmetic on the column",
        SargabilityFindingKind.LeadingWildcardLike => "LIKE with no literal prefix",
        SargabilityFindingKind.CaseFoldOnColumn => "UPPER/LOWER applied to the column",
        SargabilityFindingKind.DateFunctionOnColumn => "Date-part function applied to the column",
        SargabilityFindingKind.CharindexOrLeftOnColumn => "CHARINDEX/LEFT applied to the column",
        SargabilityFindingKind.RegexpPatternNoLiteralPrefix => "REGEXP_LIKE pattern has no anchored literal prefix",
        SargabilityFindingKind.RegexpSeekDropsMatches => "REGEXP_LIKE index seek leaves out matching rows",
        SargabilityFindingKind.LikeSeekDropsMatches => "LIKE index seek leaves out matching rows",
        SargabilityFindingKind.PartitionEliminationLost => "Partitioning column wrapped or converted, so every partition is read",
        SargabilityFindingKind.PartitionedViewMemberEliminationLost => "Partitioned view column wrapped, so every member table is read",
        SargabilityFindingKind.SpatialIndexBypassed => "Spatial predicate written so the spatial index is not used",
        SargabilityFindingKind.SpatialNearestNeighborNotIndexed => "Nearest-neighbour query that cannot use the spatial index",
        SargabilityFindingKind.SpatialNearestNeighborTargetNotConstant => "Nearest-neighbour target the spatial index cannot take",
        SargabilityFindingKind.SelectiveXmlIndexTypeMismatch => "value() type keeps the selective XML index out",
        SargabilityFindingKind.JsonIndexPathNotCovered => "JSON path the JSON index does not list",
        _ => throw new ArgumentOutOfRangeException(nameof(kind), kind, "Unhandled SargabilityFindingKind."),
    };

    private static string Tier1Explanation(SargabilityFindingKind kind) => kind switch
    {
        SargabilityFindingKind.FunctionWrappedColumn =>
            "The index stores the column's values, not the function's results, so the engine must compute the function for every row before it can compare.",
        SargabilityFindingKind.CastOrConvertOnColumn =>
            "Same as any other function on the column - the converted value is not what the index is ordered by. Converting the other side instead usually keeps the seek.",
        SargabilityFindingKind.ColumnArithmetic =>
            "The column is part of an expression rather than standing alone. Moving the arithmetic to the other side of the comparison usually restores the seek.",
        SargabilityFindingKind.LeadingWildcardLike =>
            "A pattern whose first element is %, _, a negated set or an unclosed bracket set has no literal prefix, and a b-tree can only seek on a prefix - the whole index or table is read.",
        SargabilityFindingKind.CaseFoldOnColumn =>
            "Oracle-verified: the wrap forces a scan regardless of the column's collation family - it is never a no-op for the PLAN, even when it's a no-op for the RESULT SET. See the finding's own Detail for whether this specific column's wrap is safe to delete or needs a real rewrite.",
        SargabilityFindingKind.DateFunctionOnColumn =>
            "Oracle-verified: the date-part function forces a per-row scan just like any other function wrap. Usually rewritable to a sargable literal date range (e.g. YEAR(col)=2024 becomes col >= '2024-01-01' AND col < '2025-01-01') that restores the seek.",
        SargabilityFindingKind.CharindexOrLeftOnColumn =>
            "See the finding's own Detail for whether this specific comparison is a prefix match with a real sargable rewrite (col LIKE 'x%'), or a genuine substring search with none.",
        SargabilityFindingKind.LikeSeekDropsMatches =>
            "The set [^] with nothing before the closing bracket matches any one character, but the engine builds the index range from the literal text up to the caret, so a seek never reads rows the pattern matches. Write _ for any one character.",
        SargabilityFindingKind.PartitionEliminationLost =>
            "The engine narrows the partitions to read only from a comparison of the bare partitioning column with a value; once the column sits inside a function, arithmetic or conversion, the plan reads every partition of the table, as a scan or as one seek per partition. Compare the bare column with a range instead.",
        SargabilityFindingKind.PartitionedViewMemberEliminationLost =>
            "The engine skips a member of a UNION ALL view only when a bare view column is compared with a value that contradicts the member's CHECK constraint, or with a variable it can test at run time; once the column sits inside a function, arithmetic or conversion, every member table is read. Compare the bare column with a value or a range instead.",
        SargabilityFindingKind.SpatialIndexBypassed =>
            "A spatial index is used only when the method comes first in the comparison and is compared in a recognised form. See the finding's own Detail for the form that uses the index.",
        SargabilityFindingKind.SpatialNearestNeighborNotIndexed =>
            "The spatial index is read in distance order only when the WHERE clause rules out a NULL distance; without that condition every row's distance is computed and sorted.",
        SargabilityFindingKind.SpatialNearestNeighborTargetNotConstant =>
            "The spatial index is read in distance order only when the other point is a variable or parameter of the column's type or a column of an outer row. Assign the point to a variable first.",
        SargabilityFindingKind.SelectiveXmlIndexTypeMismatch =>
            "A selective XML index answers value() only for a type compatible with the one declared for the path. See the finding's own Detail for the requested and the indexed type.",
        SargabilityFindingKind.JsonIndexPathNotCovered =>
            "A JSON index with a FOR list serves only the listed paths and what lies under them. See the finding's own Detail for the queried path.",
        SargabilityFindingKind.RegexpSeekDropsMatches =>
            "The engine builds the index range from the literal start of the pattern without applying the flags or looking at the pattern after its first quantifier or class, so a seek never reads some rows the pattern matches. See the finding's own Detail for the flag or the pattern shape.",
        _ =>
            "The pattern is a variable or expression, so the plan cannot be built around a known prefix; the engine has to assume the worst at compile time.",
    };

    private static IEnumerable<ReadableBlock> TvfFence(ScanReport report, int level, string? pathBase)
    {
        if (report.Find<TvfFenceFinding>(nameof(TvfFenceScanner)).Count == 0)
        {
            yield break;
        }

        yield return new ReadableBlock.Heading(level, $"Multi-statement/CLR TVF references acting as optimization fences ({report.Find<TvfFenceFinding>(nameof(TvfFenceScanner)).Count})");
        yield return new ReadableBlock.Paragraph(
            "A multi-statement or CLR table-valued function's body is opaque to the optimizer: its result is materialized into a statistics-less worktable and the reference carries a fixed cardinality guess (1 row under the legacy CE, 100 under 2014+), which propagates into the surrounding plan's join order, join types and memory grant. The call site reads identically to a harmless inline TVF - only the catalog tells them apart. Correlated APPLY references and fences inherited invisibly through a view/TVF layer are listed first: no engine-version mitigation rescues either.");

        foreach (var group in report.Find<TvfFenceFinding>(nameof(TvfFenceScanner))
            .GroupBy(f => f.Kind)
            .OrderBy(g => g.Key))
        {
            var ordered = group
                .OrderByDescending(f => f.Depth)
                .ThenBy(f => f.SourcePath, StringComparer.Ordinal)
                .ThenBy(f => f.Line)
                .ToList();

            yield return new ReadableBlock.Heading(level + 1, $"{TvfFenceTitle(group.Key)} ({ordered.Count})");
            yield return new ReadableBlock.Paragraph(RuleDocSite.Url(SarifRuleCatalog.TvfFenceRuleId(group.Key)));
            yield return new ReadableBlock.Table(
                [WhereHeader, "Referenced", "Fence function", "Depth", "Origin", DetailHeader],
                [.. ordered.Select(f => new List<string>
                {
                    Where(f.SourcePath, f.Line, f.DynamicSqlCallSite, pathBase, f.Confidence),
                    f.ReferencedObjectQualifiedName ?? "-",
                    f.FunctionQualifiedName is { } fn ? $"{fn} ({f.FunctionKind})" : "-",
                    f.Depth.ToString(CultureInfo.InvariantCulture),
                    f.OriginSourcePath is { } origin ? $"{Relative(origin, pathBase)}:{f.OriginLine.ToString(CultureInfo.InvariantCulture)}" : "-",
                    f.Kind == TvfFenceFindingKind.CorrelatedApply && f.CorrelatedOuterColumns is { Count: > 0 } cols
                        ? $"correlated on {string.Join(", ", cols)}"
                        : f.ReferenceFragmentText ?? "-",
                })]);
        }
    }

    private static string TvfFenceTitle(TvfFenceFindingKind kind) => kind switch
    {
        TvfFenceFindingKind.CorrelatedApply => "Correlated CROSS/OUTER APPLY (re-executes per outer row)",
        TvfFenceFindingKind.NestedUnderViewOrTvf => "Fence inherited through a view/TVF layer",
        _ => throw new ArgumentOutOfRangeException(nameof(kind), kind, "Unhandled TvfFenceFindingKind."),
    };

    private static IEnumerable<ReadableBlock> ScalarUdf(ScanReport report, int level, string? pathBase)
    {
        if (report.Find<ScalarUdfFinding>(nameof(ScalarUdfScanner)).Count == 0)
        {
            yield break;
        }

        yield return new ReadableBlock.Heading(level, $"Scalar UDF calls ({report.Find<ScalarUdfFinding>(nameof(ScalarUdfScanner)).Count})");
        yield return new ReadableBlock.Paragraph(
            "A scalar UDF executes once per row wherever it's called; pre-2019 (or on any engine when a T-SQL function proves non-inlineable, or a CLR function has data access) it also forces the whole plan serial; a CLR function without data access runs per row but leaves the plan parallel. A predicate-context call additionally loses sargability, and a call reached through a view/iTVF's own expansion inherits the same cost invisibly at every consumer. Predicate-context and lineage-inherited calls are listed first; a call the engine itself inlines (2019+ FROID) is noted but ranked no higher than Unknown/NotInlineable ones.");

        foreach (var group in report.Find<ScalarUdfFinding>(nameof(ScalarUdfScanner))
            .GroupBy(f => f.Kind)
            .OrderBy(g => g.Key))
        {
            var ordered = group
                .OrderByDescending(f => f.Depth)
                .ThenBy(f => f.SourcePath, StringComparer.Ordinal)
                .ThenBy(f => f.Line)
                .ToList();

            yield return new ReadableBlock.Heading(level + 1, $"{ScalarUdfTitle(group.Key)} ({ordered.Count})");
            yield return new ReadableBlock.Paragraph(RuleDocSite.Url(SarifRuleCatalog.ScalarUdfRuleId(group.Key)));
            yield return new ReadableBlock.Table(
                [WhereHeader, FunctionHeader, "Context", "Inlineable", "Depth", "Origin", DetailHeader],
                [.. ordered.Select(f => new List<string>
                {
                    Where(f.SourcePath, f.Line, f.DynamicSqlCallSite, pathBase, f.Confidence),
                    $"{f.FunctionQualifiedName} ({f.UdfKind})",
                    f.Context.ToString(),
                    ScalarUdfInlineabilityDisplay(f),
                    f.Depth.ToString(CultureInfo.InvariantCulture),
                    f.OriginSourcePath is { } origin ? $"{Relative(origin, pathBase)}:{f.OriginLine.ToString(CultureInfo.InvariantCulture)}" : "-",
                    ScalarUdfDetail(f),
                })]);
        }
    }

    private static IEnumerable<ReadableBlock> AnsiPaddingOffColumn(ScanReport report, int level, string? pathBase)
    {
        if (report.Find<AnsiPaddingOffColumnFinding>(nameof(AnsiPaddingOffColumnScanner)).Count == 0)
        {
            yield break;
        }

        yield return new ReadableBlock.Heading(level, $"Columns with ANSI_PADDING OFF in their own catalog state ({report.Find<AnsiPaddingOffColumnFinding>(nameof(AnsiPaddingOffColumnScanner)).Count})");
        yield return new ReadableBlock.Paragraph(
            "A VARCHAR, VARBINARY or nullable CHAR/BINARY column's own ANSI_PADDING state was fixed OFF at creation (or its last ALTER COLUMN) and stays that way regardless of any later session's own ANSI_PADDING setting - every write into it silently strips trailing blanks/zero bytes, oracle-confirmed even under a writing session with ANSI_PADDING ON.");

        yield return new ReadableBlock.Paragraph(RuleDocSite.Url(SarifRuleCatalog.ColumnAnsiPaddingOffRuleId));
        yield return new ReadableBlock.Table(
            [WhereHeader, ColumnHeader],
            [.. report.Find<AnsiPaddingOffColumnFinding>(nameof(AnsiPaddingOffColumnScanner)).Select(f => new List<string>
            {
                Where(f.SourcePath, f.Line, dynamicSqlCallSite: DynamicSqlCallSiteOf(f), pathBase, f.Confidence),
                $"{f.TableQualifiedName}.{f.ColumnName}",
            })]);
    }

    private static IEnumerable<ReadableBlock> ProcCallArgumentMismatch(ScanReport report, int level, string? pathBase)
    {
        if (report.Find<ProcCallArgumentMismatchFinding>(nameof(ProcCallArgumentMismatchScanner)).Count == 0)
        {
            yield break;
        }

        yield return new ReadableBlock.Heading(level, $"EXEC call-site argument mismatches ({report.Find<ProcCallArgumentMismatchFinding>(nameof(ProcCallArgumentMismatchScanner)).Count})");
        yield return new ReadableBlock.Paragraph(
            "A real EXEC call site has a silent narrowing conversion at parameter marshalling, not a predicate - an assignment-shaped conversion, classified the same way an INSERT/UPDATE assignment's silent data loss is. Two distinct directions can trigger it: an input parameter whose caller-side variable's declared type risks losing information on the way in (which also primes the exact mismatched value for any comparison the callee's own body makes against it), or an OUTPUT parameter whose final value risks losing information on the way back into a narrower caller-side variable after the call returns.");

        yield return new ReadableBlock.Paragraph(RuleDocSite.Url(SarifRuleCatalog.ProcCallArgumentMismatchRuleId));
        yield return new ReadableBlock.Table(
            [WhereHeader, CalleeHeader, ParameterHeader, "Direction", CallerSideExpressionHeader, CallerTypeHeader, "Parameter type", "Risk"],
            [.. report.Find<ProcCallArgumentMismatchFinding>(nameof(ProcCallArgumentMismatchScanner)).Select(f => new List<string>
            {
                Where(f.SourcePath, f.Line, dynamicSqlCallSite: DynamicSqlCallSiteOf(f), pathBase, f.Confidence),
                f.CalleeQualifiedName,
                f.FormalParameterName,
                f.IsOutputWriteback ? "OUTPUT writeback (callee -> caller)" : "input (caller -> callee)",
                f.CallerExpressionDisplay,
                f.CallerTypeDisplay,
                f.FormalParameterTypeDisplay,
                WriteLossRiskText.Summary(f.Kind),
            })]);
    }

    private static IEnumerable<ReadableBlock> TvfCallArgumentMismatch(ScanReport report, int level, string? pathBase)
    {
        if (report.Find<TvfCallArgumentMismatchFinding>(nameof(TvfCallArgumentMismatchScanner)).Count == 0)
        {
            yield break;
        }

        yield return new ReadableBlock.Heading(level, $"Function call-site argument mismatches ({report.Find<TvfCallArgumentMismatchFinding>(nameof(TvfCallArgumentMismatchScanner)).Count})");
        yield return new ReadableBlock.Paragraph(
            "A real FROM/APPLY call site invoking an inline or multi-statement table-valued function has a silent narrowing conversion at parameter marshalling, not a predicate - an assignment-shaped conversion, classified the same way an INSERT/UPDATE assignment's silent data loss is, applied to an inline TVF's own parameter boundary the same way it already applies to a stored procedure's EXEC call site.");

        yield return new ReadableBlock.Paragraph(RuleDocSite.Url(SarifRuleCatalog.TvfCallArgumentMismatchRuleId));
        yield return new ReadableBlock.Table(
            [WhereHeader, CalleeHeader, ParameterHeader, CallerSideExpressionHeader, CallerTypeHeader, "Parameter type", "Risk"],
            [.. report.Find<TvfCallArgumentMismatchFinding>(nameof(TvfCallArgumentMismatchScanner)).Select(f => new List<string>
            {
                Where(f.SourcePath, f.Line, dynamicSqlCallSite: DynamicSqlCallSiteOf(f), pathBase, f.Confidence),
                f.CalleeQualifiedName,
                f.FormalParameterName,
                f.CallerExpressionDisplay,
                f.CallerTypeDisplay,
                f.FormalParameterTypeDisplay,
                WriteLossRiskText.Summary(f.Kind),
            })]);
    }

    private static IEnumerable<ReadableBlock> ProcCallTableValuedArgumentMismatch(ScanReport report, int level, string? pathBase)
    {
        if (report.Find<ProcCallTableValuedArgumentMismatchFinding>(nameof(ProcCallTableValuedArgumentMismatchScanner)).Count == 0)
        {
            yield break;
        }

        yield return new ReadableBlock.Heading(level, $"EXEC call-site table-valued argument mismatches ({report.Find<ProcCallTableValuedArgumentMismatchFinding>(nameof(ProcCallTableValuedArgumentMismatchScanner)).Count})");
        yield return new ReadableBlock.Paragraph(
            "A real EXEC call site passes a table-valued parameter argument whose caller-side table variable was itself populated with a literal INSERT ... VALUES row that risks silent data loss against the table type's own declared column - the same assignment-shaped conversion as a scalar EXEC argument mismatch, but at the point the table variable's row data is written, since SQL Server's own table-type identity check at the call boundary is exact and cannot silently narrow.");

        yield return new ReadableBlock.Paragraph(RuleDocSite.Url(SarifRuleCatalog.ProcCallTableValuedArgumentMismatchRuleId));
        yield return new ReadableBlock.Table(
            [WhereHeader, CalleeHeader, ParameterHeader, ColumnHeader, CallerSideExpressionHeader, CallerTypeHeader, "Column type", "Risk"],
            [.. report.Find<ProcCallTableValuedArgumentMismatchFinding>(nameof(ProcCallTableValuedArgumentMismatchScanner)).Select(f => new List<string>
            {
                Where(f.SourcePath, f.Line, dynamicSqlCallSite: DynamicSqlCallSiteOf(f), pathBase, f.Confidence),
                f.CalleeQualifiedName,
                f.FormalParameterName,
                f.ColumnName,
                f.CallerExpressionDisplay,
                f.CallerTypeDisplay,
                f.ColumnTypeDisplay,
                WriteLossRiskText.Summary(f.Kind),
            })]);
    }

    private static IEnumerable<ReadableBlock> SpExecuteSqlParameterMismatch(ScanReport report, int level, string? pathBase)
    {
        if (report.Find<SpExecuteSqlParameterMismatchFinding>(nameof(SpExecuteSqlParameterMismatchScanner)).Count == 0)
        {
            yield break;
        }

        yield return new ReadableBlock.Heading(level, $"sp_executesql call-site parameter mismatches ({report.Find<SpExecuteSqlParameterMismatchFinding>(nameof(SpExecuteSqlParameterMismatchScanner)).Count})");
        yield return new ReadableBlock.Paragraph(
            "An EXEC sp_executesql call site declares its own parameter's type in the literal parameter-definition string (the second argument) and binds a caller-side variable to it - the same silent narrowing conversion as a static EXEC call's argument mismatch, but resolved from the parameter-definition string sp_executesql itself parses, not from a catalog-declared procedure signature. Two distinct directions can trigger it: an input parameter whose caller-side variable's declared type risks losing information on the way in, or an OUTPUT parameter whose final value risks losing information on the way back into a narrower caller-side variable after the call returns.");

        yield return new ReadableBlock.Paragraph(RuleDocSite.Url(SarifRuleCatalog.SpExecuteSqlParameterMismatchRuleId));
        yield return new ReadableBlock.Table(
            [WhereHeader, ParameterHeader, "Direction", CallerSideExpressionHeader, CallerTypeHeader, "Declared parameter type", "Risk"],
            [.. report.Find<SpExecuteSqlParameterMismatchFinding>(nameof(SpExecuteSqlParameterMismatchScanner)).Select(f => new List<string>
            {
                Where(f.SourcePath, f.Line, dynamicSqlCallSite: DynamicSqlCallSiteOf(f), pathBase, f.Confidence),
                f.ParameterName,
                f.IsOutputWriteback ? "OUTPUT writeback (callee -> caller)" : "input (caller -> callee)",
                f.CallerExpressionDisplay,
                f.CallerTypeDisplay,
                f.DeclaredParameterTypeDisplay,
                WriteLossRiskText.Summary(f.Kind),
            })]);
    }

    private static IEnumerable<ReadableBlock> TemporalBoundary(ScanReport report, int level, string? pathBase)
    {
        if (report.Find<TemporalBoundaryPrecisionFinding>(nameof(NonSargablePredicateScanner)).Count == 0)
        {
            yield break;
        }

        yield return new ReadableBlock.Heading(level, $"End-of-period boundary correctness bugs ({report.Find<TemporalBoundaryPrecisionFinding>(nameof(NonSargablePredicateScanner)).Count})");
        yield return new ReadableBlock.Paragraph(
            "A CORRECTNESS finding, not a sargability one - BETWEEN itself is perfectly sargable here. The upper bound literal has fewer fractional-second digits than the column's own declared TIME/DATETIME2/DATETIMEOFFSET precision, so rows whose value falls in that precision gap are silently excluded - oracle-confirmed directly (a DATETIME2(7) row at 23:59:59.9999999 is dropped by the classic '23:59:59.997' end-of-day literal). Rewrite as >= start AND < (start of the next period) instead, which has no precision gap to fall into.");

        yield return new ReadableBlock.Table(
            [WhereHeader, ColumnHeader, "Column scale", "Boundary literal", "Literal fractional digits"],
            [.. report.Find<TemporalBoundaryPrecisionFinding>(nameof(NonSargablePredicateScanner)).Select(f => new List<string>
            {
                Where(f.SourcePath, f.Line, dynamicSqlCallSite: DynamicSqlCallSiteOf(f), pathBase, f.Confidence),
                $"{f.TableQualifiedName}.{f.ColumnName}",
                f.ColumnScale.ToString(CultureInfo.InvariantCulture),
                f.BoundaryLiteralText,
                f.BoundaryLiteralFractionalDigits.ToString(CultureInfo.InvariantCulture),
            })]);
    }

    private static IEnumerable<ReadableBlock> MaxTypedColumn(ScanReport report, int level, string? pathBase)
    {
        var maxLength = report.Find<MaxTypedColumnFinding>(nameof(MaxTypedColumnScanner)).Where(f => f.Kind == NonIndexableColumnFindingKind.MaxLength).ToList();
        if (maxLength.Count > 0)
        {
            yield return new ReadableBlock.Heading(level, $"MAX-typed/json columns ({maxLength.Count})");
            yield return new ReadableBlock.Paragraph(
                "A structural catalog fact, not a comparison: VARCHAR(MAX)/NVARCHAR(MAX)/VARBINARY(MAX)/JSON columns can never be an index key column at all (SQL Server rejects them at CREATE INDEX time), so no predicate or join on them can ever seek, regardless of how they're used.");
            yield return new ReadableBlock.Paragraph(RuleDocSite.Url(SarifRuleCatalog.MaxTypedColumnRuleId(NonIndexableColumnFindingKind.MaxLength)));

            yield return new ReadableBlock.Table(
                [WhereHeader, ColumnHeader, "Type"],
                [.. maxLength.Select(f => new List<string>
                {
                    Where(f.SourcePath, f.Line, dynamicSqlCallSite: DynamicSqlCallSiteOf(f), pathBase, f.Confidence),
                    $"{f.TableQualifiedName}.{f.ColumnName}",
                    f.TypeDisplay,
                })]);
        }
    }

    private static IEnumerable<ReadableBlock> MemoryOptimizedSchemaOnlyDurability(ScanReport report, int level, string? pathBase)
    {
        if (report.Find<MemoryOptimizedSchemaOnlyDurabilityFinding>(nameof(MemoryOptimizedSchemaOnlyDurabilityScanner)).Count == 0)
        {
            yield break;
        }

        yield return new ReadableBlock.Heading(level, $"Memory-optimized table declared SCHEMA_ONLY durability ({report.Find<MemoryOptimizedSchemaOnlyDurabilityFinding>(nameof(MemoryOptimizedSchemaOnlyDurabilityScanner)).Count})");
        yield return new ReadableBlock.Paragraph(
            "A structural catalog fact: DURABILITY = SCHEMA_ONLY persists only the table's schema, not its rows - oracle-confirmed every row is lost on a server restart, failover, or database restore/attach, with no error or warning.");

        yield return new ReadableBlock.Paragraph(RuleDocSite.Url(SarifRuleCatalog.MemoryOptimizedSchemaOnlyDurabilityRuleId));
        yield return new ReadableBlock.Table(
            [WhereHeader, TableHeader],
            [.. report.Find<MemoryOptimizedSchemaOnlyDurabilityFinding>(nameof(MemoryOptimizedSchemaOnlyDurabilityScanner)).Select(f => new List<string>
            {
                Where(f.SourcePath, f.Line, dynamicSqlCallSite: DynamicSqlCallSiteOf(f), pathBase, f.Confidence),
                f.TableQualifiedName,
            })]);
    }

    private static IEnumerable<ReadableBlock> UnderLengthParameter(ScanReport report, int level, string? pathBase)
    {
        if (report.Find<UnderLengthParameterFinding>(nameof(TypedPredicateExtractor)).Count == 0)
        {
            yield break;
        }

        yield return new ReadableBlock.Heading(level, $"Predicates comparing a column against an under-length parameter ({report.Find<UnderLengthParameterFinding>(nameof(TypedPredicateExtractor)).Count})");
        yield return new ReadableBlock.Paragraph(
            "The parameter/variable/expression on the other side is declared SHORTER than the column - or with no explicit length at all (T-SQL defaults a length-less DECLARE/parameter to 1) - so the value is silently truncated before the predicate ever runs. Structural, not a per-instance proof (this pass never traces the variable's actual assigned value): it states the declared-length pairing risks truncation, the same honesty WriteLossFinding already applies to assignment-site truncation. Where the parameter feeds a LIKE pattern or a range bound, truncation changes what the comparison itself means, not just which exact value it excludes - marked in the Effect column.");

        yield return new ReadableBlock.Paragraph(RuleDocSite.Url(SarifRuleCatalog.UnderLengthParameterRuleId));
        yield return new ReadableBlock.Table(
            [WhereHeader, ColumnHeader, "Column length", "Other operand length", OperatorHeader, "Effect"],
            [.. report.Find<UnderLengthParameterFinding>(nameof(TypedPredicateExtractor)).Select(f => new List<string>
            {
                Where(f.SourcePath, f.Line, dynamicSqlCallSite: DynamicSqlCallSiteOf(f), pathBase, f.Confidence),
                $"{f.TableQualifiedName}.{f.ColumnName}",
                f.ColumnLength.ToString(CultureInfo.InvariantCulture),
                f.IsImplicitDefault ? "none (defaults to 1)" : f.OtherOperandLength!.Value.ToString(CultureInfo.InvariantCulture),
                f.Operator,
                f.ChangesRangeOrPatternShape ? "changes pattern/range shape" : "truncates compared value",
            })]);
    }

    private static IEnumerable<ReadableBlock> AnsiPaddingMismatch(ScanReport report, int level, string? pathBase)
    {
        if (report.Find<AnsiPaddingMismatchFinding>(nameof(TypedPredicateExtractor)).Count == 0)
        {
            yield break;
        }

        yield return new ReadableBlock.Heading(level, $"LIKE predicates that can never match a non-ANSI-padded column ({report.Find<AnsiPaddingMismatchFinding>(nameof(TypedPredicateExtractor)).Count})");
        yield return new ReadableBlock.Paragraph(
            "A CORRECTNESS finding, not a plan-shape one: the column's own catalog flag (sys.columns.is_ansi_padded = 0) means trailing blanks are stripped at INSERT time, so the column can never store a value ending in whitespace at all. The LIKE pattern here has significant trailing whitespace, so this predicate can never match anything the column could ever contain - oracle-confirmed directly (real seeded rows) that a plain equality comparison is NOT affected the same way, since T-SQL trims trailing spaces for '=' regardless of padding; only LIKE, where a pattern's own trailing whitespace is never trimmed, shows the real difference.");

        yield return new ReadableBlock.Paragraph(RuleDocSite.Url(SarifRuleCatalog.AnsiPaddingMismatchRuleId));
        yield return new ReadableBlock.Table(
            [WhereHeader, ColumnHeader, "Pattern"],
            [.. report.Find<AnsiPaddingMismatchFinding>(nameof(TypedPredicateExtractor)).Select(f => new List<string>
            {
                Where(f.SourcePath, f.Line, dynamicSqlCallSite: DynamicSqlCallSiteOf(f), pathBase, f.Confidence),
                $"{f.TableQualifiedName}.{f.ColumnName}",
                f.PatternLiteralText,
            })]);
    }

    private static IEnumerable<ReadableBlock> CatchAllPredicate(ScanReport report, int level, string? pathBase)
    {
        if (report.Find<CatchAllPredicateFinding>(nameof(CatchAllPredicateScanner)).Count == 0)
        {
            yield break;
        }

        yield return new ReadableBlock.Heading(level, $"Catch-all / kitchen-sink predicates ({report.Find<CatchAllPredicateFinding>(nameof(CatchAllPredicateScanner)).Count})");
        yield return new ReadableBlock.Paragraph(
            "The classic '(Col = @p OR @p IS NULL)' optional-filter idiom (Erland Sommarskog, \"Dynamic Search Conditions in T-SQL\") - one cached plan must stay correct for every NULL/non-NULL state of @p, typically forcing a scan regardless of what value a given call actually passes. Not a claim about what a specific already-compiled plan is doing right now - a structural risk report. Suppressed entirely (not merely downgraded) when the statement carries OPTION (RECOMPILE) or the procedure is WITH RECOMPILE, both of which let the optimizer see the real value on each call and fully resolve this risk. Rows on a confirmed-indexed column are listed first.");

        yield return new ReadableBlock.Paragraph(RuleDocSite.Url(SarifRuleCatalog.CatchAllPredicateRuleId));
        yield return new ReadableBlock.Table(
            [WhereHeader, ColumnHeader, ParameterHeader, IndexedHeader],
            [.. report.Find<CatchAllPredicateFinding>(nameof(CatchAllPredicateScanner))
                .OrderByDescending(f => f.Indexed)
                .ThenBy(f => f.SourcePath, StringComparer.Ordinal)
                .ThenBy(f => f.Line)
                .Select(f => new List<string>
            {
                Where(f.SourcePath, f.Line, dynamicSqlCallSite: DynamicSqlCallSiteOf(f), pathBase, f.Confidence),
                $"{f.TableQualifiedName}.{f.ColumnName}",
                f.ParameterName,
                f.Indexed ? "yes" : "no",
            })]);
    }

    private static IEnumerable<ReadableBlock> LocalVariablePredicate(ScanReport report, int level, string? pathBase)
    {
        if (report.Find<LocalVariablePredicateFinding>(nameof(TypedPredicateExtractor)).Count == 0)
        {
            yield break;
        }

        yield return new ReadableBlock.Heading(level, $"Predicates against a local variable, not a parameter ({report.Find<LocalVariablePredicateFinding>(nameof(TypedPredicateExtractor)).Count})");
        yield return new ReadableBlock.Paragraph(
            "Purely informational, not a sargability claim: the predicate is still fully sargable and WILL seek if the column is indexed. The compared value came from a DECLARE'd local variable, not a formal parameter, so it is invisible to the cardinality estimator (Microsoft's own documented behavior - the optimizer uses a value-independent estimate instead of a value-specific one). Whether a bad estimate actually matters depends on data-distribution facts this pass cannot see - listed for awareness, not as a proven defect. Suppressed entirely when the statement carries OPTION (RECOMPILE) or the procedure is WITH RECOMPILE, since a per-execution recompile lets the optimizer see the variable's real current value.");

        yield return new ReadableBlock.Paragraph(RuleDocSite.Url(SarifRuleCatalog.LocalVariablePredicateRuleId));
        yield return new ReadableBlock.Table(
            [WhereHeader, ColumnHeader, "Variable", OperatorHeader, IndexedHeader],
            [.. report.Find<LocalVariablePredicateFinding>(nameof(TypedPredicateExtractor)).Select(f => new List<string>
            {
                Where(f.SourcePath, f.Line, dynamicSqlCallSite: DynamicSqlCallSiteOf(f), pathBase, f.Confidence),
                $"{f.TableQualifiedName}.{f.ColumnName}",
                f.VariableName,
                f.Operator,
                f.Indexed switch { true => "yes", false => "no", null => "unresolved" },
            })]);
    }

    private static IEnumerable<ReadableBlock> FilteredIndexParameterMismatch(ScanReport report, int level, string? pathBase)
    {
        if (report.Find<FilteredIndexParameterMismatchFinding>(nameof(TypedPredicateExtractor)).Count == 0)
        {
            yield break;
        }

        yield return new ReadableBlock.Heading(level, $"Filtered index not matched because the query compares a filter column to a parameter/variable ({report.Find<FilteredIndexParameterMismatchFinding>(nameof(TypedPredicateExtractor)).Count})");
        yield return new ReadableBlock.Paragraph(
            "A real access-path defect, confirmed in executed plans: the optimizer matches a filtered index only when the query's own conditions imply the index filter, using per-column intervals and not-null conditions. A parameter or local variable gives it only that the column is not null, never a value, so the index is not used and the plan carries an unmatched-indexes warning, even when the runtime value would satisfy the filter. Not a cardinality-estimate risk like a plain local-variable predicate; the access path itself is unavailable. A statement carrying OPTION (RECOMPILE) embeds the value and is not reported; a procedure created WITH RECOMPILE still is.");

        yield return new ReadableBlock.Paragraph(RuleDocSite.Url(SarifRuleCatalog.FilteredIndexParameterMismatchRuleId));
        yield return new ReadableBlock.Table(
            [WhereHeader, ColumnHeader, "Filtered index", "Filter", "Variable", OperatorHeader],
            [.. report.Find<FilteredIndexParameterMismatchFinding>(nameof(TypedPredicateExtractor)).Select(f => new List<string>
            {
                Where(f.SourcePath, f.Line, dynamicSqlCallSite: DynamicSqlCallSiteOf(f), pathBase, f.Confidence),
                $"{f.TableQualifiedName}.{f.ColumnName}",
                f.IndexName ?? "<unnamed>",
                f.FilterDefinition,
                f.VariableName,
                f.Operator,
            })]);
    }

    private static IEnumerable<ReadableBlock> ParameterReassignmentPredicate(ScanReport report, int level, string? pathBase)
    {
        if (report.Find<ParameterReassignmentPredicateFinding>(nameof(ParameterReassignmentPredicateScanner)).Count == 0)
        {
            yield break;
        }

        yield return new ReadableBlock.Heading(level, $"Predicates against a reassigned formal parameter ({report.Find<ParameterReassignmentPredicateFinding>(nameof(ParameterReassignmentPredicateScanner)).Count})");
        yield return new ReadableBlock.Paragraph(
            "Purely informational, not a sargability claim: the predicate is still fully sargable and WILL seek if the column is indexed. The compared value is a formal parameter that is reassigned (SET/SELECT) on every statically reachable path before this predicate runs - an estimate compiled with the procedure is built from the caller's original argument, not the value this comparison uses (a statement-level recompile uses the current value). Distinct from a predicate against a plain DECLARE'd local variable (never sniffable to begin with) - here a value that WAS sniffable had its sniffed value invalidated by the procedure's own code. Suppressed entirely when the statement carries OPTION (RECOMPILE) or the procedure is WITH RECOMPILE.");

        yield return new ReadableBlock.Paragraph(RuleDocSite.Url(SarifRuleCatalog.ParameterReassignmentPredicateRuleId));
        yield return new ReadableBlock.Table(
            [WhereHeader, ColumnHeader, ParameterHeader, OperatorHeader, IndexedHeader, "Reassigned at"],
            [.. report.Find<ParameterReassignmentPredicateFinding>(nameof(ParameterReassignmentPredicateScanner)).Select(f => new List<string>
            {
                Where(f.SourcePath, f.Line, dynamicSqlCallSite: DynamicSqlCallSiteOf(f), pathBase, f.Confidence),
                $"{f.TableQualifiedName}.{f.ColumnName}",
                f.ParameterName,
                f.Operator,
                f.Indexed ? "yes" : "no",
                $"line {f.ReassignmentLine}",
            })]);
    }

    private static IEnumerable<ReadableBlock> ForcedParameterization(ScanReport report, int level, string? pathBase)
    {
        if (report.Find<ForcedParameterizationFinding>(nameof(ForcedParameterizationScanner)).Count == 0)
        {
            yield break;
        }

        yield return new ReadableBlock.Heading(level, $"Dynamic SQL values forced parameterization leaves in place ({report.Find<ForcedParameterizationFinding>(nameof(ForcedParameterizationScanner)).Count})");
        yield return new ReadableBlock.Paragraph(
            "Live-mode only, reported only when the target database has PARAMETERIZATION FORCED on. A value that changes between executions is spliced into a position of a dynamic SQL string that the engine does not parameterize, so each distinct value compiles its own plan.");

        foreach (var group in report.Find<ForcedParameterizationFinding>(nameof(ForcedParameterizationScanner)).GroupBy(f => f.Kind).OrderBy(g => g.Key))
        {
            var ordered = group.ToList();
            yield return new ReadableBlock.Heading(level + 1, $"{HumanizeKindName(group.Key.ToString())} ({ordered.Count})");
            yield return new ReadableBlock.Paragraph(RuleDocSite.Url(SarifRuleCatalog.ForcedParameterizationRuleId(group.Key)));
            yield return new ReadableBlock.Table(
                [WhereHeader, DetailHeader],
                [.. ordered.Select(f => new List<string>
                {
                    Where(f.SourcePath, f.Line, dynamicSqlCallSite: DynamicSqlCallSiteOf(f), pathBase, f.Confidence),
                    f.DetailText,
                })]);
        }
    }

    private static IEnumerable<ReadableBlock> DeprecatedSyntax(ScanReport report, int level, string? pathBase)
    {
        if (report.Find<DeprecatedSyntaxFinding>(nameof(DeprecatedSyntaxScanner)).Count == 0)
        {
            yield break;
        }

        yield return new ReadableBlock.Heading(level, $"Comparisons to NULL that never match ({report.Find<DeprecatedSyntaxFinding>(nameof(DeprecatedSyntaxScanner)).Count})");
        yield return new ReadableBlock.Paragraph(
            "Under the default ANSI_NULLS ON setting a comparison to the NULL literal with = or <> never matches any row, including a genuinely NULL value.");

        foreach (var group in report.Find<DeprecatedSyntaxFinding>(nameof(DeprecatedSyntaxScanner)).GroupBy(f => f.Kind).OrderBy(g => g.Key))
        {
            var ordered = group.ToList();
            yield return new ReadableBlock.Heading(level + 1, $"{HumanizeKindName(group.Key.ToString())} ({ordered.Count})");
            yield return new ReadableBlock.Paragraph(RuleDocSite.Url(SarifRuleCatalog.DeprecatedSyntaxRuleId(group.Key)));
            yield return new ReadableBlock.Table(
                [WhereHeader, DetailHeader],
                [.. ordered.Select(f => new List<string>
                {
                    Where(f.SourcePath, f.Line, dynamicSqlCallSite: DynamicSqlCallSiteOf(f), pathBase, f.Confidence),
                    f.DetailText,
                })]);
        }
    }

    private static IEnumerable<ReadableBlock> ControlFlowRisk(ScanReport report, int level, string? pathBase)
    {
        if (report.Find<ControlFlowRiskFinding>(nameof(ControlFlowRiskScanner)).Count == 0)
        {
            yield break;
        }

        yield return new ReadableBlock.Heading(level, $"Cursor and control-flow risks ({report.Find<ControlFlowRiskFinding>(nameof(ControlFlowRiskScanner)).Count})");
        yield return new ReadableBlock.Paragraph(
            "A cursor FETCH whose INTO list doesn't match its own cursor's defining SELECT column count (always fails at runtime, Msg 16924), an empty CATCH block (silently swallows every error), output emitted from a trigger (a SELECT or PRINT sent back to whatever connection fired the DML, not the calling application), a NOLOCK/READUNCOMMITTED dirty-read hint, the same expression passed twice to one call, a reference to @@IDENTITY (session-wide scope, prefer SCOPE_IDENTITY()), a GOTO statement, a simple CASE with no ELSE (silently evaluates to NULL when nothing matches), or a non-deterministic function (NEWID/RAND/CRYPT_GEN_RANDOM) used as a CASE input (oracle-confirmed to be re-evaluated separately per WHEN comparison, making every branch effectively unreachable).");

        foreach (var group in report.Find<ControlFlowRiskFinding>(nameof(ControlFlowRiskScanner)).GroupBy(f => f.Kind).OrderBy(g => g.Key))
        {
            var ordered = group.ToList();
            yield return new ReadableBlock.Heading(level + 1, $"{HumanizeKindName(group.Key.ToString())} ({ordered.Count})");
            yield return new ReadableBlock.Paragraph(RuleDocSite.Url(SarifRuleCatalog.ControlFlowRiskRuleId(group.Key)));
            yield return new ReadableBlock.Table(
                [WhereHeader, DetailHeader],
                [.. ordered.Select(f => new List<string>
                {
                    Where(f.SourcePath, f.Line, dynamicSqlCallSite: DynamicSqlCallSiteOf(f), pathBase, f.Confidence),
                    f.DetailText,
                })]);
        }
    }

    private static IEnumerable<ReadableBlock> IndexDesign(ScanReport report, int level, string? pathBase)
    {
        if (report.Find<IndexDesignFinding>(nameof(IndexDesignScanner)).Count == 0)
        {
            yield break;
        }

        yield return new ReadableBlock.Heading(level, $"Physical/schema index design ({report.Find<IndexDesignFinding>(nameof(IndexDesignScanner)).Count})");
        yield return new ReadableBlock.Paragraph(
            "Live-mode only. A heap (no clustered index) carrying nonclustered indexes, and the sharper sibling, a heap whose own PRIMARY KEY is declared NONCLUSTERED - both pay an 8-byte RID lookup instead of a clustering-key seek. Clustering-key quality: a non-unique clustered index (hidden 4-byte uniquifier), and a uniqueidentifier clustered key defaulted to NEWID() (random insert order fragments the B-tree; NEWSEQUENTIALID() does not fire here). Also: duplicate/prefix-subsumed indexes, unindexed foreign keys, disabled/hypothetical indexes, a filtered index whose filter columns are absent from its own key/INCLUDE list, deprecated LOB column types (text/ntext/image, and timestamp vs. rowversion as a naming-only note), a float/real column used as an index key, and a statistics object marked NORECOMPUTE.");

        foreach (var group in report.Find<IndexDesignFinding>(nameof(IndexDesignScanner)).GroupBy(f => f.Kind).OrderBy(g => g.Key))
        {
            var ordered = group.ToList();
            yield return new ReadableBlock.Heading(level + 1, $"{HumanizeKindName(group.Key.ToString())} ({ordered.Count})");
            yield return new ReadableBlock.Paragraph(RuleDocSite.Url(SarifRuleCatalog.IndexDesignRuleId(group.Key)));
            yield return new ReadableBlock.Table(
                [WhereHeader, IndexHeader, DetailHeader],
                [.. ordered.Select(f => new List<string>
                {
                    Where(f.SourcePath, f.Line, dynamicSqlCallSite: DynamicSqlCallSiteOf(f), pathBase, f.Confidence),
                    f.IndexName ?? (IsTableLevelIndexDesignKind(f.Kind) ? "(table-level)" : "<unnamed>"),
                    f.DetailText,
                })]);
        }
    }

    private static bool IsTableLevelIndexDesignKind(IndexDesignFindingKind kind) => kind switch
    {
        IndexDesignFindingKind.UnindexedForeignKey => true,
        _ => false,
    };

    private static IEnumerable<ReadableBlock> FloatEquality(ScanReport report, int level, string? pathBase)
    {
        if (report.Find<FloatEqualityFinding>(nameof(FloatEqualityPredicateScanner)).Count == 0)
        {
            yield break;
        }

        yield return new ReadableBlock.Heading(level, $"Float/real equality predicates ({report.Find<FloatEqualityFinding>(nameof(FloatEqualityPredicateScanner)).Count})");
        yield return new ReadableBlock.Paragraph(
            "A WHERE/ON equality predicate (=) compares a float/real (IEEE-754 approximate) column - a correctness risk, not a performance one: two values a person would call the same number can carry a different bit pattern and compare unequal, silently returning the wrong rows regardless of plan shape or indexing. Direct base-table columns in the immediate statement's own FROM clause only - a predicate reached through a view/CTE/derived table is not analyzed by this v1.");

        yield return new ReadableBlock.Paragraph(RuleDocSite.Url(SarifRuleCatalog.FloatEqualityRuleId));
        yield return new ReadableBlock.Table(
            [WhereHeader, ColumnHeader, "Type", DetailHeader],
            [.. report.Find<FloatEqualityFinding>(nameof(FloatEqualityPredicateScanner)).Select(f => new List<string>
            {
                Where(f.SourcePath, f.Line, dynamicSqlCallSite: DynamicSqlCallSiteOf(f), pathBase, f.Confidence),
                $"{f.TableQualifiedName}.{f.ColumnName}",
                f.TypeDisplay,
                $"Compared with = at line {f.Line}, column {f.Column}.",
            })]);
    }

    private static IEnumerable<ReadableBlock> LevelSemantics(ScanReport report, int level, string? pathBase) =>
        RuleSummarySection<LevelSemanticsFinding>(
            report,
            nameof(LevelSemanticsScanner),
            level,
            pathBase,
            "Conversions and arithmetic whose result depends on the database compatibility level",
            "Each expression returns a different value, or NULL, or an error, depending on whether the database compatibility level is below 130. The level is a database setting, so the result changes without any code change when the database level is raised.",
            "Expression",
            new FindingColumns<LevelSemanticsFinding>(f => f.RuleId, f => f.SourcePath, f => f.Line, f => f.Expression, LevelSemanticsText.Message));

    private static IEnumerable<ReadableBlock> CompatibilityPerformance(ScanReport report, int level, string? pathBase) =>
        RuleSummarySection<CompatibilityPerformanceFinding>(
            report,
            nameof(CompatibilityPerformanceScanner),
            level,
            pathBase,
            "Plan-shape and estimate behaviours gated by compatibility level",
            "These plan-shape and fixed-estimate rules change deterministically at the named compatibility level.",
            "Target",
            new FindingColumns<CompatibilityPerformanceFinding>(f => f.RuleId, f => f.SourcePath, f => f.Line, f => f.TargetName, CompatibilityPerformanceText.Message));

    private readonly record struct FindingColumns<TFinding>(Func<TFinding, string> RuleIdOf, Func<TFinding, string> SourcePathOf, Func<TFinding, int> LineOf, Func<TFinding, string> SubjectOf, Func<TFinding, string> MessageOf);

    private static IEnumerable<ReadableBlock> RuleSummarySection<TFinding>(
        ScanReport report,
        string scannerName,
        int level,
        string? pathBase,
        string headingPrefix,
        string intro,
        string subjectHeader,
        FindingColumns<TFinding> columns)
        where TFinding : IFinding
    {
        var (ruleIdOf, sourcePathOf, lineOf, subjectOf, messageOf) = columns;

        var findings = report.Find<TFinding>(scannerName);
        if (findings.Count == 0)
        {
            yield break;
        }

        yield return new ReadableBlock.Heading(level, $"{headingPrefix} ({findings.Count})");
        yield return new ReadableBlock.Paragraph(intro);
        foreach (var ruleId in findings.Select(ruleIdOf).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal))
        {
            yield return new ReadableBlock.Paragraph(RuleDocSite.Url(ruleId));
        }

        yield return new ReadableBlock.Table(
            [WhereHeader, subjectHeader, DetailHeader],
            [.. findings.Select(f => new List<string>
            {
                Where(sourcePathOf(f), lineOf(f), dynamicSqlCallSite: DynamicSqlCallSiteOf(f), pathBase, f.Confidence),
                subjectOf(f),
                messageOf(f),
            })]);
    }

    private static IEnumerable<ReadableBlock> DateTimeEquality(ScanReport report, int level, string? pathBase)
    {
        var findings = report.Find<DateTimeEqualityFinding>(nameof(DateTimeEqualityScanner));
        if (findings.Count == 0)
        {
            yield break;
        }

        yield return new ReadableBlock.Heading(level, $"DATETIME values compared with finer types ({findings.Count})");
        yield return new ReadableBlock.Paragraph(
            "A comparison sets a DATETIME value beside a DATETIME2 or DATETIMEOFFSET value that keeps three or more decimal places. From compatibility level 130 the DATETIME value is compared exactly, so a value showing the same milliseconds does not compare equal and rows are silently left out; below level 130 the same comparison matches and orders those values differently.");
        yield return new ReadableBlock.Paragraph(RuleDocSite.Url(SarifRuleCatalog.DateTimeEqualityRuleId));
        yield return new ReadableBlock.Table(
            [WhereHeader, "DATETIME operand", "Finer operand", DetailHeader],
            [.. findings.Select(f => new List<string>
            {
                Where(f.SourcePath, f.Line, dynamicSqlCallSite: DynamicSqlCallSiteOf(f), pathBase, f.Confidence),
                f.DateTimeOperand,
                $"{f.FinerOperand} ({f.FinerTypeDisplay})",
                $"Compared ({f.Comparison}) at line {f.Line}, column {f.Column}.",
            })]);
    }

    private static IEnumerable<ReadableBlock> ExactApproximateComparison(ScanReport report, int level, string? pathBase)
    {
        var findings = report.Find<ExactApproximateComparisonFinding>(nameof(ExactApproximateComparisonScanner));
        if (findings.Count == 0)
        {
            yield break;
        }

        yield return new ReadableBlock.Heading(level, $"Exact numeric columns compared with float/real columns ({findings.Count})");
        yield return new ReadableBlock.Paragraph(
            "A WHERE/ON comparison sets an exact numeric column beside a float/real column. The engine converts the exact side to the approximate type first, so distinct exact values beyond that type's precision compare as equal - a silently wrong result, not a performance one.");
        yield return new ReadableBlock.Paragraph(RuleDocSite.Url(SarifRuleCatalog.ExactApproximateComparisonRuleId));
        yield return new ReadableBlock.Table(
            [WhereHeader, "Exact column", "Approximate column", DetailHeader],
            [.. findings.Select(f => new List<string>
            {
                Where(f.SourcePath, f.Line, dynamicSqlCallSite: DynamicSqlCallSiteOf(f), pathBase, f.Confidence),
                $"{f.ExactColumn} ({f.ExactTypeDisplay})",
                $"{f.ApproximateColumn} ({f.ApproximateTypeDisplay})",
                $"Compared at line {f.Line}, column {f.Column}.",
            })]);
    }

    private static IEnumerable<ReadableBlock> FloatOrderDependentAggregate(ScanReport report, int level, string? pathBase)
    {
        if (report.Find<FloatOrderDependentAggregateFinding>(nameof(FloatOrderDependentAggregateScanner)).Count == 0)
        {
            yield break;
        }

        yield return new ReadableBlock.Heading(level, $"Float/real columns in order-dependent aggregates ({report.Find<FloatOrderDependentAggregateFinding>(nameof(FloatOrderDependentAggregateScanner)).Count})");
        yield return new ReadableBlock.Paragraph(
            "SUM/AVG/PRODUCT/VAR/VARP/STDEV/STDEVP is applied to a float/real (IEEE-754 approximate) column, or to an arithmetic/CAST/CONVERT expression (including one involving a float literal constant) whose result type is float/real - these aggregates accumulate their running result in an order that depends on plan shape (serial vs parallel, degree of parallelism), so the identical aggregate over identical data can return a different bit pattern across runs, silently. MIN/MAX/COUNT are unaffected and not flagged.");

        yield return new ReadableBlock.Paragraph(RuleDocSite.Url(SarifRuleCatalog.FloatOrderDependentAggregateRuleId));
        yield return new ReadableBlock.Table(
            [WhereHeader, ColumnHeader, "Type", "Aggregate", DetailHeader],
            [.. report.Find<FloatOrderDependentAggregateFinding>(nameof(FloatOrderDependentAggregateScanner)).Select(f => new List<string>
            {
                Where(f.SourcePath, f.Line, dynamicSqlCallSite: DynamicSqlCallSiteOf(f), pathBase, f.Confidence),
                $"{f.TableQualifiedName}.{f.ColumnName}",
                f.TypeDisplay,
                f.AggregateFunctionName,
                $"Aggregated at line {f.Line}, column {f.Column}.",
            })]);
    }

    private static IEnumerable<ReadableBlock> IsNullReplacementValueTruncation(ScanReport report, int level, string? pathBase)
    {
        var findings = report.Find<IsNullReplacementValueTruncationFinding>(nameof(IsNullReplacementValueTruncationScanner));
        if (findings.Count == 0)
        {
            yield break;
        }

        yield return new ReadableBlock.Heading(level, $"ISNULL replacement value silently narrowed to check-expression type ({findings.Count})");
        yield return new ReadableBlock.Paragraph(
            "ISNULL(check_expression, replacement_value) always returns check_expression's exact type, unlike COALESCE, which merges the widest type across every argument - when replacement_value's own type is wider, it is silently rounded, truncated, or has its trailing characters cut on the way in, with no error.");

        yield return new ReadableBlock.Paragraph(RuleDocSite.Url(SarifRuleCatalog.IsNullReplacementValueTruncationRuleId));
        yield return new ReadableBlock.Table(
            [WhereHeader, "Check expression", "Check expression type", "Replacement value", "Replacement value type", "Risk"],
            [.. findings.Select(f => new List<string>
            {
                Where(f.SourcePath, f.Line, dynamicSqlCallSite: DynamicSqlCallSiteOf(f), pathBase, f.Confidence),
                f.CheckExpressionDisplay,
                f.CheckExpressionTypeDisplay,
                f.ReplacementValueDisplay,
                f.ReplacementValueTypeDisplay,
                WriteLossRiskText.Summary(f.Kind),
            })]);
    }

    private static IEnumerable<ReadableBlock> DynamicDataMasking(ScanReport report, int level, string? pathBase)
    {
        var findings = report.Find<DynamicDataMaskingFinding>(nameof(DynamicDataMaskingScanner));
        if (findings.Count == 0)
        {
            yield break;
        }

        yield return new ReadableBlock.Heading(level, $"Dynamic Data Masking silently defeated ({findings.Count})");
        yield return new ReadableBlock.Paragraph(
            "A masked column is used in a predicate/ordering/grouping context, where the engine evaluates against the real underlying value regardless of masking, or is used inside a computed SELECT-list expression, where the engine silently replaces the whole expression's result with the masking function's fixed sentinel instead of a real computed value - either way, masking's intended protection is defeated with no error and no visible sign at the call site.");

        yield return new ReadableBlock.Paragraph(RuleDocSite.Url(SarifRuleCatalog.DynamicDataMaskingRuleId(DynamicDataMaskingFindingKind.PredicateExposure)));
        yield return new ReadableBlock.Table(
            [WhereHeader, ColumnHeader, "Masking function", "Kind", "Context", DetailHeader],
            [.. findings.Select(f => new List<string>
            {
                Where(f.SourcePath, f.Line, dynamicSqlCallSite: DynamicSqlCallSiteOf(f), pathBase, f.Confidence),
                $"{f.TableQualifiedName}.{f.ColumnName}",
                f.MaskingFunctionName,
                f.Kind == DynamicDataMaskingFindingKind.PredicateExposure ? "Real-value exposure" : "Sentinel collapse",
                f.ContextDescription,
                $"Referenced at line {f.Line}, column {f.Column}.",
            })]);
    }

    private static IEnumerable<ReadableBlock> QueryAntiPattern(ScanReport report, int level, string? pathBase)
    {
        if (report.Find<QueryAntiPatternFinding>(nameof(QueryAntiPatternScanner)).Count == 0)
        {
            yield break;
        }

        yield return new ReadableBlock.Heading(level, $"Query anti-patterns ({report.Find<QueryAntiPatternFinding>(nameof(QueryAntiPatternScanner)).Count})");
        yield return new ReadableBlock.Paragraph(
            "Structurally-provable query shapes from two DBA-script-family sweep batches: a table variable used as a query source under a low compatibility level or a growing WHILE loop (stale/fixed cardinality estimate), a table-valued parameter read that forfeits Parameter Sensitive Plan optimization, a WHILE loop doing single-row DML keyed to its own tracked variable (RBAR), COUNT(*) assigned to a variable then compared only to zero (a real full-set scan, unlike the inline scalar-subquery form the optimizer already rewrites), a SELECT DISTINCT join not backed by a unique index, an unqualified table reference at a real query site, two MERGE hazards (missing HOLDLOCK, an unconditional DELETE branch), and a multi-row INSERT into a unique index built with IGNORE_DUP_KEY.");

        foreach (var group in report.Find<QueryAntiPatternFinding>(nameof(QueryAntiPatternScanner)).GroupBy(f => f.Kind).OrderBy(g => g.Key))
        {
            var ordered = group.ToList();
            yield return new ReadableBlock.Heading(level + 1, $"{HumanizeKindName(group.Key.ToString())} ({ordered.Count})");
            yield return new ReadableBlock.Paragraph(RuleDocSite.Url(SarifRuleCatalog.QueryAntiPatternRuleId(group.Key)));
            yield return new ReadableBlock.Table(
                [WhereHeader, DetailHeader],
                [.. ordered.Select(f => new List<string>
                {
                    Where(f.SourcePath, f.Line, dynamicSqlCallSite: DynamicSqlCallSiteOf(f), pathBase, f.Confidence),
                    f.DetailText,
                })]);
        }
    }

    private static IEnumerable<ReadableBlock> IndexCoverage(ScanReport report, int level, string? pathBase)
    {
        if (report.Find<IndexCoverageFinding>(nameof(IndexCoverageScanner)).Count == 0)
        {
            yield break;
        }

        yield return new ReadableBlock.Heading(level, $"Index-coverage shapes ({report.Find<IndexCoverageFinding>(nameof(IndexCoverageScanner)).Count})");
        yield return new ReadableBlock.Paragraph(
            "A WHERE-equality seek against a base table's own single candidate nonclustered index (never fired when a real alternative index exists too) whose key + INCLUDE columns do not cover every other column the statement references on that table - oracle-confirmed via real plan XML that this shape produces a Key/RID Lookup (Lookup=\"1\") per matched row.");

        yield return new ReadableBlock.Paragraph(RuleDocSite.Url(SarifRuleCatalog.IndexCoverageRuleId(IndexCoverageFindingKind.KeyLookupProneIndex)));
        yield return new ReadableBlock.Table(
            [WhereHeader, TableHeader, IndexHeader, "Uncovered columns"],
            [.. report.Find<IndexCoverageFinding>(nameof(IndexCoverageScanner)).Select(f => new List<string>
            {
                Where(f.SourcePath, f.Line, dynamicSqlCallSite: DynamicSqlCallSiteOf(f), pathBase, f.Confidence),
                f.TableQualifiedName,
                f.IndexName ?? "<unnamed>",
                string.Join(", ", f.UncoveredColumns),
            })]);
    }

    private static IEnumerable<ReadableBlock> TriggerCorrectness(ScanReport report, int level, string? pathBase)
    {
        if (report.Find<TriggerCorrectnessFinding>(nameof(TriggerCorrectnessScanner)).Count == 0)
        {
            yield break;
        }

        yield return new ReadableBlock.Heading(level, $"Trigger correctness ({report.Find<TriggerCorrectnessFinding>(nameof(TriggerCorrectnessScanner)).Count})");
        yield return new ReadableBlock.Paragraph(
            "A variable assigned from a single, unspecified row of inserted/deleted with no WHERE/TOP/aggregate - oracle-confirmed to silently bind an arbitrary row's value (and discard the rest) the moment the trigger's own DML affects more than one row - plus the sharper sub-kind where that value then drives a keyed UPDATE/DELETE straight-line in the same trigger body.");

        foreach (var group in report.Find<TriggerCorrectnessFinding>(nameof(TriggerCorrectnessScanner)).GroupBy(f => f.Kind).OrderBy(g => g.Key))
        {
            var ordered = group.ToList();
            yield return new ReadableBlock.Heading(level + 1, $"{HumanizeKindName(group.Key.ToString())} ({ordered.Count})");
            yield return new ReadableBlock.Paragraph(RuleDocSite.Url(SarifRuleCatalog.TriggerCorrectnessRuleId(group.Key)));
            yield return new ReadableBlock.Table(
                [WhereHeader, "Trigger", DetailHeader],
                [.. ordered.Select(f => new List<string>
                {
                    Where(f.SourcePath, f.Line, dynamicSqlCallSite: DynamicSqlCallSiteOf(f), pathBase, f.Confidence),
                    f.TriggerQualifiedName,
                    f.DetailText,
                })]);
        }
    }

    private static IEnumerable<ReadableBlock> NotInNullableSubquery(ScanReport report, int level, string? pathBase)
    {
        if (report.Find<NotInNullableSubqueryFinding>(nameof(NotInNullableSubqueryScanner)).Count == 0)
        {
            yield break;
        }

        yield return new ReadableBlock.Heading(level, $"NOT IN over a nullable subquery column ({report.Find<NotInNullableSubqueryFinding>(nameof(NotInNullableSubqueryScanner)).Count})");
        yield return new ReadableBlock.Paragraph(
            "'x NOT IN (SELECT y FROM t)' where y is a nullable column - a three-valued-logic correctness trap, not a plan-shape one. The instant the subquery produces one NULL row, the whole predicate evaluates to UNKNOWN for every outer row, so the query silently returns ZERO rows instead of the expected anti-join result - independent of any index or plan choice. Never fires when the subquery column is NOT NULL, or when the subquery already filters it with an unconditional 'WHERE y IS NOT NULL'.");

        yield return new ReadableBlock.Paragraph(RuleDocSite.Url(SarifRuleCatalog.NotInNullableSubqueryRuleId));
        yield return new ReadableBlock.Table(
            [WhereHeader, "Outer column", "Subquery column", IndexedHeader],
            [.. report.Find<NotInNullableSubqueryFinding>(nameof(NotInNullableSubqueryScanner)).Select(f => new List<string>
            {
                Where(f.SourcePath, f.Line, dynamicSqlCallSite: DynamicSqlCallSiteOf(f), pathBase, f.Confidence),
                f.OuterColumnName ?? "<expression>",
                $"{f.SubqueryTableQualifiedName}.{f.SubqueryColumnName}",
                f.SubqueryColumnIndexed ? "yes" : "no",
            })]);
    }

    private static IEnumerable<ReadableBlock> NonUniqueUpdateSource(ScanReport report, int level, string? pathBase)
    {
        if (report.Find<NonUniqueUpdateSourceFinding>(nameof(NonUniqueUpdateSourceScanner)).Count == 0)
        {
            yield break;
        }

        yield return new ReadableBlock.Heading(level, $"UPDATE ... FROM without source uniqueness ({report.Find<NonUniqueUpdateSourceFinding>(nameof(NonUniqueUpdateSourceScanner)).Count})");
        yield return new ReadableBlock.Paragraph(
            "The joined source's own join columns carry no unique index/constraint - if a target row ever matches more than one source row, SQL Server silently picks a value from an unspecified one of them (plan-dependent, not guaranteed stable across executions). MERGE raises a hard error in this exact situation instead of picking silently. A structural defect, not a 'wrong for current data' one: no current duplicate has to exist for the statement to be unsafe, only the schema's own absence of a uniqueness guarantee. Never fires when the source's join columns are covered by a genuine unique index/constraint, or when the SET clause never reads from the non-unique source.");

        yield return new ReadableBlock.Paragraph(RuleDocSite.Url(SarifRuleCatalog.NonUniqueUpdateSourceRuleId));
        yield return new ReadableBlock.Table(
            [WhereHeader, TargetHeader, SourceHeader, "Join columns", "SET columns"],
            [.. report.Find<NonUniqueUpdateSourceFinding>(nameof(NonUniqueUpdateSourceScanner)).Select(f => new List<string>
            {
                Where(f.SourcePath, f.Line, dynamicSqlCallSite: DynamicSqlCallSiteOf(f), pathBase, f.Confidence),
                f.TargetTableQualifiedName,
                f.SourceTableQualifiedName,
                string.Join(", ", f.JoinColumnNames),
                string.Join(", ", f.SetColumnNames),
            })]);
    }

    private static IEnumerable<ReadableBlock> CheckConstraintPredicateContradiction(ScanReport report, int level, string? pathBase)
    {
        if (report.Find<CheckConstraintPredicateContradictionFinding>(nameof(CheckConstraintPredicateContradictionScanner)).Count == 0)
        {
            yield break;
        }

        yield return new ReadableBlock.Heading(level, $"Predicates provably contradicting a trusted CHECK constraint or NOT NULL fact ({report.Find<CheckConstraintPredicateContradictionFinding>(nameof(CheckConstraintPredicateContradictionScanner)).Count})");
        yield return new ReadableBlock.Paragraph(
            "A WHERE predicate compares a column to a literal (or literal range) that is provably disjoint from a trusted, enabled CHECK constraint's own interval, or tests IS NULL against a column the catalog declares NOT NULL - oracle-confirmed the optimizer itself proves the branch unsatisfiable at compile time and folds it to a Constant Scan, so it can never return a row.");

        foreach (var group in report.Find<CheckConstraintPredicateContradictionFinding>(nameof(CheckConstraintPredicateContradictionScanner)).GroupBy(f => f.Kind).OrderBy(g => g.Key))
        {
            var ordered = group.ToList();
            var title = group.Key == CheckConstraintPredicateContradictionKind.CheckConstraintInterval ? "Contradicts a trusted CHECK constraint interval" : "IS NULL against a NOT NULL column";
            yield return new ReadableBlock.Heading(level + 1, $"{title} ({ordered.Count})");
            yield return new ReadableBlock.Paragraph(RuleDocSite.Url(SarifRuleCatalog.CheckConstraintPredicateContradictionRuleId(group.Key)));
            yield return new ReadableBlock.Table(
                [WhereHeader, TableHeader, ColumnHeader, ConstraintHeader],
                [.. ordered.Select(f => new List<string>
                {
                    Where(f.SourcePath, f.Line, dynamicSqlCallSite: DynamicSqlCallSiteOf(f), pathBase, f.Confidence),
                    f.TableQualifiedName,
                    f.ColumnName,
                    f.ConstraintName ?? "-",
                })]);
        }
    }

    private static IEnumerable<ReadableBlock> ForcedSerial(ScanReport report, int level, string? pathBase)
    {
        if (report.Find<ForcedSerialFinding>(nameof(ForcedSerialScanner)).Count == 0)
        {
            yield break;
        }

        yield return new ReadableBlock.Heading(level, $"Forced-serial constructs ({report.Find<ForcedSerialFinding>(nameof(ForcedSerialScanner)).Count})");
        yield return new ReadableBlock.Paragraph(
            "Four independent, oracle-confirmed constructs (a table-variable modification, an OUTPUT clause returned to the client, a FAST_FORWARD cursor and a non-parallelizable intrinsic such as @@TRANCOUNT) that force SQL Server to disable parallelism (effective MAXDOP 1) for the statement/query that contains them - a performance-cost finding, not a correctness one, since the result never changes, only its cost. A table-variable modification's forced-serial scope is the one containing statement, not the whole batch/procedure. A FAST_FORWARD cursor (or the equivalent bare FORWARD_ONLY READ_ONLY) forces its own defining query serial - the opposite of the common 'always use LOCAL FAST_FORWARD' fetch-overhead advice, which remains correct advice for a different reason. STATIC/KEYSET/DYNAMIC cursors do not trigger this. A statement that carries OPTION (MAXDOP 1) is already serial because of the hint, so none of the four is reported for it.");

        foreach (var group in report.Find<ForcedSerialFinding>(nameof(ForcedSerialScanner))
            .GroupBy(f => f.Kind)
            .OrderBy(g => g.Key))
        {
            var ordered = group.OrderBy(f => f.SourcePath, StringComparer.Ordinal).ThenBy(f => f.Line).ThenBy(f => f.Column).ToList();

            yield return new ReadableBlock.Heading(level + 1, $"{ForcedSerialTitle(group.Key)} ({ordered.Count})");
            yield return new ReadableBlock.Paragraph(RuleDocSite.Url(SarifRuleCatalog.ForcedSerialRuleId(group.Key)));
            yield return new ReadableBlock.Table(
                [WhereHeader, ModuleHeader, DetailHeader],
                [.. ordered.Select(f => new List<string>
                {
                    Where(f.SourcePath, f.Line, dynamicSqlCallSite: DynamicSqlCallSiteOf(f), pathBase, f.Confidence),
                    f.ModuleQualifiedName,
                    f.DetailText ?? UnknownDisplay,
                })]);
        }
    }

    private static string ForcedSerialTitle(ForcedSerialFindingKind kind) => kind switch
    {
        ForcedSerialFindingKind.TableVariableModification => "Table variable modification",
        ForcedSerialFindingKind.FastForwardCursor => "FAST_FORWARD cursor",
        ForcedSerialFindingKind.DynamicCursor => "DYNAMIC cursor",
        ForcedSerialFindingKind.NonParallelizableIntrinsic => "Non-parallelizable intrinsic",
        ForcedSerialFindingKind.OutputReturnedToClient => "OUTPUT returned to client",
        ForcedSerialFindingKind.UpdatingWritebackVariable => "Variable assigned from itself",
        ForcedSerialFindingKind.InsertBelowParallelInsertLevel => "Serial INSERT below compatibility level 130",
        ForcedSerialFindingKind.TablockInsertBlocked => "Serial INSERT despite TABLOCK",
        ForcedSerialFindingKind.RowCountLimitForcesSerialInsert => "Serial insert under SET ROWCOUNT",
        ForcedSerialFindingKind.TooManyColumnsForExchange => "Serial plan from too many columns",
        ForcedSerialFindingKind.MemoryOptimizedModification => "Serial plan from modifying a memory-optimized table",
        ForcedSerialFindingKind.SelfReferencingLobModification => "Serial plan from a self-reading change to LOB data",
        ForcedSerialFindingKind.JsonIndexUpdate => "Serial UPDATE of a JSON-indexed column",
        ForcedSerialFindingKind.ClrTableFunctionDataAccess => "Serial plan from a CLR table function that reads data",
        ForcedSerialFindingKind.MemoryOptimizedReadBelowParallelLevel => "Serial read of a memory-optimized table below compatibility level 130",
        ForcedSerialFindingKind.IdentityIntoSerialInsert => "SELECT INTO with IDENTITY()",
        _ => throw new ArgumentOutOfRangeException(nameof(kind), kind, "Unhandled ForcedSerialFindingKind."),
    };

    private static IEnumerable<ReadableBlock> UntrustedConstraint(ScanReport report, int level, string? pathBase)
    {
        if (report.Find<UntrustedConstraintFinding>(nameof(UntrustedConstraintScanner)).Count == 0)
        {
            yield break;
        }

        yield return new ReadableBlock.Heading(level, $"Untrusted constraints ({report.Find<UntrustedConstraintFinding>(nameof(UntrustedConstraintScanner)).Count})");
        yield return new ReadableBlock.Paragraph(
            "A CHECK or FOREIGN KEY constraint the engine itself does not trust - left behind by ALTER TABLE ... WITH NOCHECK, by a bulk load run without CHECK_CONSTRAINTS, or by NOT FOR REPLICATION. The constraint may not actually hold over existing rows, so the optimizer cannot use it for constraint-based rewrites (a CHECK predicate, or a join to the parent that reads none of its columns). A disabled constraint is not reported - it's openly off, not silently weaker than it looks.");

        foreach (var group in report.Find<UntrustedConstraintFinding>(nameof(UntrustedConstraintScanner)).GroupBy(f => f.Kind).OrderBy(g => g.Key))
        {
            var ordered = group.ToList();
            yield return new ReadableBlock.Heading(level + 1, $"{(group.Key == UntrustedConstraintFindingKind.ForeignKey ? "FOREIGN KEY" : "CHECK constraint")} ({ordered.Count})");
            yield return new ReadableBlock.Paragraph(RuleDocSite.Url(SarifRuleCatalog.UntrustedConstraintRuleId(group.Key)));
            yield return new ReadableBlock.Table(
                [WhereHeader, ConstraintHeader, TableHeader],
                [.. ordered.Select(f => new List<string>
                {
                    Where(f.SourcePath, f.Line, dynamicSqlCallSite: DynamicSqlCallSiteOf(f), pathBase, f.Confidence),
                    f.ConstraintName,
                    f.TableQualifiedName,
                })]);
        }
    }

    private static IEnumerable<ReadableBlock> CheckConstraint(ScanReport report, int level, string? pathBase)
    {
        if (report.Find<CheckConstraintFinding>(nameof(CheckConstraintScanner)).Count == 0)
        {
            yield break;
        }

        yield return new ReadableBlock.Heading(level, $"CHECK constraint text correctness ({report.Find<CheckConstraintFinding>(nameof(CheckConstraintScanner)).Count})");
        yield return new ReadableBlock.Paragraph(
            "A CHECK constraint whose own predicate text is wrong, independent of trust state. \"NULL not handled\": a nullable column's predicate has no IS NULL/IS NOT NULL test anywhere against it, so a NULL value silently passes under three-valued logic even though the constraint reads as if it forbids bad data. \"On IDENTITY column\": the predicate directly references an IDENTITY column - the counter advances through every failed insert, so a numeric-threshold CHECK here drifts as the counter climbs instead of staying fixed (a one-sided 'greater than' threshold fails deterministically until the counter catches up, then silently stops mattering forever; a one-sided 'less than' threshold does the opposite; other predicate shapes aren't guaranteed to settle either way).");

        foreach (var group in report.Find<CheckConstraintFinding>(nameof(CheckConstraintScanner)).GroupBy(f => f.Kind).OrderBy(g => g.Key))
        {
            var ordered = group.ToList();
            var title = group.Key == CheckConstraintFindingKind.NullNotHandled ? "NULL not handled" : "On IDENTITY column";
            yield return new ReadableBlock.Heading(level + 1, $"{title} ({ordered.Count})");
            yield return new ReadableBlock.Paragraph(RuleDocSite.Url(SarifRuleCatalog.CheckConstraintRuleId(group.Key)));
            yield return new ReadableBlock.Table(
                [WhereHeader, ConstraintHeader, TableHeader, ColumnHeader],
                [.. ordered.Select(f => new List<string>
                {
                    Where(f.SourcePath, f.Line, dynamicSqlCallSite: DynamicSqlCallSiteOf(f), pathBase, f.Confidence),
                    f.ConstraintName,
                    f.TableQualifiedName,
                    f.ColumnName,
                })]);
        }
    }

    private static IEnumerable<ReadableBlock> StaleSelectStarView(ScanReport report, int level, string? pathBase)
    {
        if (report.Find<StaleSelectStarViewFinding>(nameof(StaleSelectStarViewScanner)).Count == 0)
        {
            yield break;
        }

        yield return new ReadableBlock.Heading(level, $"SELECT * view stale against base table's current shape ({report.Find<StaleSelectStarViewFinding>(nameof(StaleSelectStarViewScanner)).Count})");
        yield return new ReadableBlock.Paragraph(
            "A view's own outermost SELECT * over a single base table has a compiled column list (frozen at CREATE/ALTER/sp_refreshview time) that no longer matches that base table's current column list - a later ALTER TABLE ADD/DROP COLUMN never propagates to the view. If a drop and a later add shifted column identity, the view may be silently surfacing real data under a stale, wrong column label, not merely missing/adding a column.");

        yield return new ReadableBlock.Paragraph(RuleDocSite.Url(SarifRuleCatalog.StaleSelectStarViewRuleId));
        yield return new ReadableBlock.Table(
            [WhereHeader, "View", "Base table", "View's columns", "Table's current columns"],
            [.. report.Find<StaleSelectStarViewFinding>(nameof(StaleSelectStarViewScanner)).Select(f => new List<string>
            {
                Where(f.SourcePath, f.Line, dynamicSqlCallSite: DynamicSqlCallSiteOf(f), pathBase, f.Confidence),
                f.ViewQualifiedName,
                f.BaseTableQualifiedName,
                string.Join(", ", f.ViewCompiledColumns),
                string.Join(", ", f.BaseTableCurrentColumns),
            })]);
    }

    private static IEnumerable<ReadableBlock> BareTopNoOrderBy(ScanReport report, int level, string? pathBase)
    {
        if (report.Find<BareTopNoOrderByFinding>(nameof(BareTopNoOrderByScanner)).Count == 0)
        {
            yield break;
        }

        yield return new ReadableBlock.Heading(level, $"Bare TOP with no ORDER BY ({report.Find<BareTopNoOrderByFinding>(nameof(BareTopNoOrderByScanner)).Count})");
        yield return new ReadableBlock.Paragraph(
            "A TOP (n) with no ORDER BY anywhere in the same query. SQL Server's own documentation does not guarantee which rows TOP returns, or their order, without an explicit ORDER BY - the returned row set can change run to run with plan choice, parallelism, or statistics drift. TOP (100) PERCENT is excluded: 100 percent of a result set is every row regardless of TOP's own row-selection nondeterminism.");

        yield return new ReadableBlock.Paragraph(RuleDocSite.Url(SarifRuleCatalog.BareTopNoOrderByRuleId));
        yield return new ReadableBlock.Table(
            [WhereHeader],
            [.. report.Find<BareTopNoOrderByFinding>(nameof(BareTopNoOrderByScanner)).Select(f => new List<string>
            {
                Where(f.SourcePath, f.Line, dynamicSqlCallSite: DynamicSqlCallSiteOf(f), pathBase, f.Confidence),
            })]);
    }

    private static IEnumerable<ReadableBlock> VariableAccumulationOrderByExpression(ScanReport report, int level, string? pathBase)
    {
        var findings = report.Find<VariableAccumulationOrderByExpressionFinding>(nameof(VariableAccumulationOrderByExpressionScanner));
        if (findings.Count == 0)
        {
            yield break;
        }

        yield return new ReadableBlock.Heading(level, $"Variable accumulation ordered by an expression ({findings.Count})");
        yield return new ReadableBlock.Paragraph(
            "A SELECT that assigns a variable from an expression reading that variable, ordered by an expression the engine cannot map back to an input column. The Sort then sits above the computed values, so the assignment runs for every row before sorting, each row sees the variable's starting value, and only the last sorted row's contribution is kept, with no error.");

        yield return new ReadableBlock.Paragraph(RuleDocSite.Url(SarifRuleCatalog.VariableAccumulationOrderByExpressionRuleId));
        yield return new ReadableBlock.Table(
            [WhereHeader, "Table", "Variable", "ORDER BY", "Shape"],
            [.. findings.Select(f => new List<string>
            {
                Where(f.SourcePath, f.Line, dynamicSqlCallSite: DynamicSqlCallSiteOf(f), pathBase, f.Confidence),
                f.TableQualifiedName,
                f.Variable,
                f.OrderByText,
                f.Shape,
            })]);
    }

    private static IEnumerable<ReadableBlock> OrderByCollationTertiaryKey(ScanReport report, int level, string? pathBase)
    {
        var findings = report.Find<OrderByCollationTertiaryKeyFinding>(nameof(OrderByCollationTertiaryKeyScanner));
        if (findings.Count == 0)
        {
            yield break;
        }

        yield return new ReadableBlock.Heading(level, $"ORDER BY on a SQL collation that adds a tertiary sort key ({findings.Count})");
        yield return new ReadableBlock.Paragraph(
            "An ORDER BY on a char or varchar column whose SQL collation carries the tertiary flag. SQL Server appends a hidden tertiary_weights(column) sort key, so an index on the column cannot deliver the order and the plan sorts the rows (a TopN Sort under TOP) where a non-flagged collation would read the index in order. The cost grows with the number of rows sorted, so it depends on production data volume.");

        yield return new ReadableBlock.Paragraph(RuleDocSite.Url(SarifRuleCatalog.OrderByCollationTertiaryKeyRuleId));
        yield return new ReadableBlock.Table(
            [WhereHeader, "Table", "Column", "Collation", "Index"],
            [.. findings.Select(f => new List<string>
            {
                Where(f.SourcePath, f.Line, dynamicSqlCallSite: DynamicSqlCallSiteOf(f), pathBase, f.Confidence),
                f.TableQualifiedName,
                f.ColumnName,
                f.CollationName,
                f.IndexName,
            })]);
    }

    private static IEnumerable<ReadableBlock> StringAggMissingOrder(ScanReport report, int level, string? pathBase)
    {
        if (report.Find<StringAggMissingOrderFinding>(nameof(StringAggMissingOrderScanner)).Count == 0)
        {
            yield break;
        }

        yield return new ReadableBlock.Heading(level, $"STRING_AGG with no WITHIN GROUP (ORDER BY ...) ({report.Find<StringAggMissingOrderFinding>(nameof(StringAggMissingOrderScanner)).Count})");
        yield return new ReadableBlock.Paragraph(
            "A STRING_AGG call with no WITHIN GROUP (ORDER BY ...) clause. STRING_AGG always compiles to a Stream Aggregate, so the concatenation order follows whatever order the plan's access path/sort feeds it - oracle-confirmed that adding an index changes that order with no error or warning.");

        yield return new ReadableBlock.Paragraph(RuleDocSite.Url(SarifRuleCatalog.StringAggMissingOrderRuleId));
        yield return new ReadableBlock.Table(
            [WhereHeader],
            [.. report.Find<StringAggMissingOrderFinding>(nameof(StringAggMissingOrderScanner)).Select(f => new List<string>
            {
                Where(f.SourcePath, f.Line, dynamicSqlCallSite: DynamicSqlCallSiteOf(f), pathBase, f.Confidence),
            })]);
    }

    private static IEnumerable<ReadableBlock> ForXmlPathMissingOrder(ScanReport report, int level, string? pathBase)
    {
        if (report.Find<ForXmlPathMissingOrderFinding>(nameof(ForXmlPathMissingOrderScanner)).Count == 0)
        {
            yield break;
        }

        yield return new ReadableBlock.Heading(level, $"FOR XML PATH concatenation with no ORDER BY ({report.Find<ForXmlPathMissingOrderFinding>(nameof(ForXmlPathMissingOrderScanner)).Count})");
        yield return new ReadableBlock.Paragraph(
            "A SELECT ... FOR XML PATH string-concatenation idiom with no ORDER BY. Oracle-confirmed the row order feeding this idiom is not guaranteed and changes silently with the chosen plan (e.g. an added or dropped index) - the same missing-order gap STRING_AGG has.");

        yield return new ReadableBlock.Paragraph(RuleDocSite.Url(SarifRuleCatalog.ForXmlPathMissingOrderRuleId));
        yield return new ReadableBlock.Table(
            [WhereHeader],
            [.. report.Find<ForXmlPathMissingOrderFinding>(nameof(ForXmlPathMissingOrderScanner)).Select(f => new List<string>
            {
                Where(f.SourcePath, f.Line, dynamicSqlCallSite: DynamicSqlCallSiteOf(f), pathBase, f.Confidence),
            })]);
    }

    private static IEnumerable<ReadableBlock> ForXmlAutoMissingOrder(ScanReport report, int level, string? pathBase)
    {
        var findings = report.Find<ForXmlAutoMissingOrderFinding>(nameof(ForXmlAutoMissingOrderScanner));
        if (findings.Count == 0)
        {
            yield break;
        }

        yield return new ReadableBlock.Heading(level, $"FOR XML AUTO with no ORDER BY ({findings.Count})");
        yield return new ReadableBlock.Paragraph(
            "FOR XML AUTO with no ORDER BY has no guaranteed row order - element order and parent-child nesting change whenever an index or plan change reorders the rows.");

        yield return new ReadableBlock.Paragraph(RuleDocSite.Url(SarifRuleCatalog.ForXmlAutoMissingOrderRuleId));
        yield return new ReadableBlock.Table(
            [WhereHeader],
            [.. findings.Select(f => new List<string>
            {
                Where(f.SourcePath, f.Line, dynamicSqlCallSite: DynamicSqlCallSiteOf(f), pathBase, f.Confidence),
            })]);
    }

    private static IEnumerable<ReadableBlock> ModuleIgnoredSetOption(ScanReport report, int level, string? pathBase)
    {
        var findings = report.Find<ModuleIgnoredSetOptionFinding>(nameof(ModuleIgnoredSetOptionScanner));
        if (findings.Count == 0)
        {
            yield break;
        }

        yield return new ReadableBlock.Heading(level, $"SET ANSI_NULLS / QUOTED_IDENTIFIER ignored inside module ({findings.Count})");
        yield return new ReadableBlock.Paragraph(
            "SET ANSI_NULLS and SET QUOTED_IDENTIFIER inside a stored procedure, function, or trigger body are silently ignored; the module uses its CREATE-time setting.");

        yield return new ReadableBlock.Paragraph(RuleDocSite.Url(SarifRuleCatalog.ModuleIgnoredSetOptionRuleId));
        yield return new ReadableBlock.Table(
            [WhereHeader, "Module", "Option", "Setting"],
            [.. findings.Select(f => new List<string>
            {
                Where(f.SourcePath, f.Line, dynamicSqlCallSite: DynamicSqlCallSiteOf(f), pathBase, f.Confidence),
                f.ModuleName,
                f.OptionName,
                f.RequestedSetting,
            })]);
    }

    private static IEnumerable<ReadableBlock> JsonArrayAggMissingOrder(ScanReport report, int level, string? pathBase)
    {
        if (report.Find<JsonArrayAggMissingOrderFinding>(nameof(JsonArrayAggMissingOrderScanner)).Count == 0)
        {
            yield break;
        }

        yield return new ReadableBlock.Heading(level, $"JSON_ARRAYAGG with no ORDER BY ({report.Find<JsonArrayAggMissingOrderFinding>(nameof(JsonArrayAggMissingOrderScanner)).Count})");
        yield return new ReadableBlock.Paragraph(
            "A JSON_ARRAYAGG call with no ORDER BY inside its own argument list. Oracle-confirmed the array element order is not guaranteed and changes silently with the chosen plan (e.g. an added or dropped index) - the same missing-order gap STRING_AGG and FOR XML PATH have. JSON_ARRAYAGG orders itself differently from those two: the ORDER BY goes inside the call's own argument list (JSON_ARRAYAGG(col ORDER BY col)), not in a WITHIN GROUP clause - WITHIN GROUP (ORDER BY ...) after JSON_ARRAYAGG is silently accepted by the engine and has no effect on the output order at all.");

        yield return new ReadableBlock.Paragraph(RuleDocSite.Url(SarifRuleCatalog.JsonArrayAggMissingOrderRuleId));
        yield return new ReadableBlock.Table(
            [WhereHeader],
            [.. report.Find<JsonArrayAggMissingOrderFinding>(nameof(JsonArrayAggMissingOrderScanner)).Select(f => new List<string>
            {
                Where(f.SourcePath, f.Line, dynamicSqlCallSite: DynamicSqlCallSiteOf(f), pathBase, f.Confidence),
            })]);
    }

    private static IEnumerable<ReadableBlock> JsonObjectDuplicateKey(ScanReport report, int level, string? pathBase)
    {
        if (report.Find<JsonObjectDuplicateKeyFinding>(nameof(JsonObjectDuplicateKeyScanner)).Count == 0)
        {
            yield break;
        }

        yield return new ReadableBlock.Heading(level, $"JSON_OBJECT with a repeated literal key ({report.Find<JsonObjectDuplicateKeyFinding>(nameof(JsonObjectDuplicateKeyScanner)).Count})");
        yield return new ReadableBlock.Paragraph(
            "A JSON_OBJECT call with the same literal key string written twice. Oracle-confirmed the engine accepts this with no error and emits both keys into the JSON text (with RETURNING json only the first is kept), and JSON_VALUE and equivalent single-value readers always resolve to the first occurrence - every later value written under that same key is silently discarded.");

        yield return new ReadableBlock.Paragraph(RuleDocSite.Url(SarifRuleCatalog.JsonObjectDuplicateKeyRuleId));
        yield return new ReadableBlock.Table(
            [WhereHeader, "Duplicate key"],
            [.. report.Find<JsonObjectDuplicateKeyFinding>(nameof(JsonObjectDuplicateKeyScanner)).Select(f => new List<string>
            {
                Where(f.SourcePath, f.Line, dynamicSqlCallSite: DynamicSqlCallSiteOf(f), pathBase, f.Confidence),
                f.DuplicateKey,
            })]);
    }

    private static IEnumerable<ReadableBlock> JsonPathCaseCollision(ScanReport report, int level, string? pathBase)
    {
        var findings = report.Find<JsonPathCaseCollisionFinding>(nameof(JsonPathCaseCollisionScanner));
        if (findings.Count == 0)
        {
            yield break;
        }

        yield return new ReadableBlock.Heading(level, $"json paths differing only in letter case in one query ({findings.Count})");
        yield return new ReadableBlock.Paragraph(
            "Two json paths used on json columns in one query differ only in letter case. The engine parses both through one case-insensitive path cache, so the later path is evaluated as the first one and returns that key's value instead of the key with the different case. Whether the result differs depends on the keys the documents hold.");

        yield return new ReadableBlock.Paragraph(RuleDocSite.Url(SarifRuleCatalog.JsonPathCaseCollisionRuleId));
        yield return new ReadableBlock.Table(
            [WhereHeader, "Function", "Path", "Earlier path"],
            [.. findings.Select(f => new List<string>
            {
                Where(f.SourcePath, f.Line, dynamicSqlCallSite: DynamicSqlCallSiteOf(f), pathBase, f.Confidence),
                f.FunctionName,
                f.PathText,
                f.FirstPathText,
            })]);
    }

    private static IEnumerable<ReadableBlock> JsonObjectKeyNotSupported(ScanReport report, int level, string? pathBase)
    {
        var findings = report.Find<JsonObjectKeyNotSupportedFinding>(nameof(JsonObjectKeyNotSupportedScanner));
        if (findings.Count == 0)
        {
            yield break;
        }

        yield return new ReadableBlock.Heading(level, $"JSON_OBJECT RETURNING json with an unsupported key type ({findings.Count})");
        yield return new ReadableBlock.Paragraph(
            "A JSON_OBJECT call with RETURNING json whose key is a char, nchar, binary, varbinary, money, smallmoney, uniqueidentifier or xml value. The json constructor does not support those key types and writes the literal key \"KeyNotSupported\" instead of the key value, with no error.");

        yield return new ReadableBlock.Paragraph(RuleDocSite.Url(SarifRuleCatalog.JsonObjectKeyNotSupportedRuleId));
        yield return new ReadableBlock.Table(
            [WhereHeader, "Key", "Type"],
            [.. findings.Select(f => new List<string>
            {
                Where(f.SourcePath, f.Line, dynamicSqlCallSite: DynamicSqlCallSiteOf(f), pathBase, f.Confidence),
                f.KeyText,
                f.KeyType,
            })]);
    }

    private static IEnumerable<ReadableBlock> JsonReturningFloatRounded(ScanReport report, int level, string? pathBase)
    {
        var findings = report.Find<JsonReturningFloatRoundedFinding>(nameof(JsonReturningFloatRoundedScanner));
        if (findings.Count == 0)
        {
            yield break;
        }

        yield return new ReadableBlock.Heading(level, $"JSON constructor storing a float as numeric(38,10) ({findings.Count})");
        yield return new ReadableBlock.Paragraph(
            "A JSON_OBJECT, JSON_ARRAY, JSON_OBJECTAGG or JSON_ARRAYAGG call with RETURNING json over a float or real value. The json type stores that value as numeric(38,10): fractional digits past the tenth are rounded away and a magnitude of 1e28 or more raises an overflow error. Whether a stored value loses digits depends on the data.");

        yield return new ReadableBlock.Paragraph(RuleDocSite.Url(SarifRuleCatalog.JsonReturningFloatRoundedRuleId));
        yield return new ReadableBlock.Table(
            [WhereHeader, "Function", "Argument", "Type"],
            [.. findings.Select(f => new List<string>
            {
                Where(f.SourcePath, f.Line, dynamicSqlCallSite: DynamicSqlCallSiteOf(f), pathBase, f.Confidence),
                f.FunctionName,
                f.ArgumentText,
                f.ArgumentType,
            })]);
    }

    private static IEnumerable<ReadableBlock> EditDistanceCappedComparison(ScanReport report, int level, string? pathBase)
    {
        if (report.Find<EditDistanceCappedComparisonFinding>(nameof(EditDistanceCappedComparisonScanner)).Count == 0)
        {
            yield break;
        }

        yield return new ReadableBlock.Heading(level, $"EDIT_DISTANCE compared with a value above its own max_distance ({report.Find<EditDistanceCappedComparisonFinding>(nameof(EditDistanceCappedComparisonScanner)).Count})");
        yield return new ReadableBlock.Paragraph(
            "EDIT_DISTANCE with a literal max_distance never returns more than that value - the engine stops and returns the cap as soon as the distance reaches it. A comparison that needs a larger result can never be true.");

        yield return new ReadableBlock.Paragraph(RuleDocSite.Url(SarifRuleCatalog.EditDistanceCappedComparisonRuleId));
        yield return new ReadableBlock.Table(
            [WhereHeader, "max_distance", "Comparison"],
            [.. report.Find<EditDistanceCappedComparisonFinding>(nameof(EditDistanceCappedComparisonScanner)).Select(f => new List<string>
            {
                Where(f.SourcePath, f.Line, dynamicSqlCallSite: DynamicSqlCallSiteOf(f), pathBase, f.Confidence),
                f.MaxDistance.ToString(System.Globalization.CultureInfo.InvariantCulture),
                $"{f.Operator} {f.Comparand}",
            })]);
    }

    private static IEnumerable<ReadableBlock> EditDistanceMultiByteVarchar(ScanReport report, int level, string? pathBase)
    {
        var findings = report.Find<EditDistanceMultiByteVarcharFinding>(nameof(EditDistanceMultiByteVarcharScanner));
        if (findings.Count == 0)
        {
            yield break;
        }

        yield return new ReadableBlock.Heading(level, $"Edit distance or Jaro-Winkler scoring multi-byte varchar byte-wise ({findings.Count})");
        yield return new ReadableBlock.Paragraph(
            "EDIT_DISTANCE_SIMILARITY scores all varchar operands on raw bytes, and EDIT_DISTANCE, JARO_WINKLER_DISTANCE, and JARO_WINKLER_SIMILARITY score DBCS varchar operands on raw bytes.");

        yield return new ReadableBlock.Paragraph(RuleDocSite.Url(SarifRuleCatalog.EditDistanceMultiByteVarcharRuleId));
        yield return new ReadableBlock.Table(
            [WhereHeader, "Function", "Column", "Collation"],
            [.. findings.Select(f => new List<string>
            {
                Where(f.SourcePath, f.Line, dynamicSqlCallSite: DynamicSqlCallSiteOf(f), pathBase, f.Confidence),
                f.FunctionName,
                f.ColumnName,
                f.CollationName,
            })]);
    }

    private static IEnumerable<ReadableBlock> UnistrUnpairedSurrogate(ScanReport report, int level, string? pathBase)
    {
        if (report.Find<UnistrUnpairedSurrogateFinding>(nameof(UnistrUnpairedSurrogateScanner)).Count == 0)
        {
            yield break;
        }

        yield return new ReadableBlock.Heading(level, $"UNISTR escape with an unpaired surrogate ({report.Find<UnistrUnpairedSurrogateFinding>(nameof(UnistrUnpairedSurrogateScanner)).Count})");
        yield return new ReadableBlock.Paragraph(
            "A UNISTR() string literal contains a \\XXXX or \\+XXXXXX escape sequence naming a UTF-16 surrogate code point with no matching pair immediately alongside it. Oracle-confirmed the engine accepts this with no error, producing a value that silently contains an ill-formed, unpaired surrogate code unit.");

        yield return new ReadableBlock.Paragraph(RuleDocSite.Url(SarifRuleCatalog.UnistrUnpairedSurrogateRuleId));
        yield return new ReadableBlock.Table(
            [WhereHeader, "Escape sequence"],
            [.. report.Find<UnistrUnpairedSurrogateFinding>(nameof(UnistrUnpairedSurrogateScanner)).Select(f => new List<string>
            {
                Where(f.SourcePath, f.Line, dynamicSqlCallSite: DynamicSqlCallSiteOf(f), pathBase, f.Confidence),
                f.EscapeSequence,
            })]);
    }

    private static IEnumerable<ReadableBlock> RegexpReplaceDollarBackreference(ScanReport report, int level, string? pathBase)
    {
        if (report.Find<RegexpReplaceBackreferenceFinding>(nameof(RegexpReplaceBackreferenceScanner)).Count == 0)
        {
            yield break;
        }

        yield return new ReadableBlock.Heading(level, $"REGEXP_REPLACE backreference that does not substitute ({report.Find<RegexpReplaceBackreferenceFinding>(nameof(RegexpReplaceBackreferenceScanner)).Count})");
        yield return new ReadableBlock.Paragraph(
            "A REGEXP_REPLACE() replacement string refers to a captured group in a way that never substitutes it: $N passes through into the output unchanged, and \\N with no such capturing group in the pattern is replaced with nothing. Neither raises an error.");

        yield return new ReadableBlock.Paragraph(RuleDocSite.Url(SarifRuleCatalog.RegexpReplaceDollarBackreferenceRuleId));
        yield return new ReadableBlock.Paragraph(RuleDocSite.Url(SarifRuleCatalog.RegexpReplaceMissingGroupRuleId));
        yield return new ReadableBlock.Table(
            [WhereHeader, "Token"],
            [.. report.Find<RegexpReplaceBackreferenceFinding>(nameof(RegexpReplaceBackreferenceScanner)).Select(f => new List<string>
            {
                Where(f.SourcePath, f.Line, dynamicSqlCallSite: DynamicSqlCallSiteOf(f), pathBase, f.Confidence),
                f.Token,
            })]);
    }

    private static IEnumerable<ReadableBlock> RegexpDefaultCaseSensitiveOnCiColumn(ScanReport report, int level, string? pathBase)
    {
        if (report.Find<RegexpDefaultCaseSensitiveOnCiColumnFinding>(nameof(RegexpDefaultCaseSensitiveOnCiColumnScanner)).Count == 0)
        {
            yield break;
        }

        yield return new ReadableBlock.Heading(level, $"REGEXP_* call defaults to case-sensitive on a case-insensitive column ({report.Find<RegexpDefaultCaseSensitiveOnCiColumnFinding>(nameof(RegexpDefaultCaseSensitiveOnCiColumnScanner)).Count})");
        yield return new ReadableBlock.Paragraph(
            "A REGEXP_LIKE/REGEXP_REPLACE/REGEXP_COUNT/REGEXP_SUBSTR call's subject column has a case-insensitive collation, but the call has no match_type argument ending in 'i'. Oracle-confirmed the engine matches case-sensitively by default regardless of the operand's collation, unlike every other T-SQL string comparison.");

        yield return new ReadableBlock.Paragraph(RuleDocSite.Url(SarifRuleCatalog.RegexpDefaultCaseSensitiveOnCiColumnRuleId));
        yield return new ReadableBlock.Table(
            [WhereHeader, FunctionHeader, ColumnHeader],
            [.. report.Find<RegexpDefaultCaseSensitiveOnCiColumnFinding>(nameof(RegexpDefaultCaseSensitiveOnCiColumnScanner)).Select(f => new List<string>
            {
                Where(f.SourcePath, f.Line, dynamicSqlCallSite: DynamicSqlCallSiteOf(f), pathBase, f.Confidence),
                f.FunctionName,
                $"{f.TableQualifiedName}.{f.ColumnName}",
            })]);
    }

    private static IEnumerable<ReadableBlock> RegexpAccentInsensitiveColumn(ScanReport report, int level, string? pathBase)
    {
        if (report.Find<RegexpAccentInsensitiveColumnFinding>(nameof(RegexpAccentInsensitiveColumnScanner)).Count == 0)
        {
            yield break;
        }

        yield return new ReadableBlock.Heading(level, $"REGEXP_* call on an accent-insensitive column has no accent-insensitive match mode ({report.Find<RegexpAccentInsensitiveColumnFinding>(nameof(RegexpAccentInsensitiveColumnScanner)).Count})");
        yield return new ReadableBlock.Paragraph(
            "A REGEXP_LIKE/REGEXP_REPLACE/REGEXP_COUNT/REGEXP_SUBSTR/REGEXP_MATCHES/REGEXP_SPLIT_TO_TABLE call's subject column has an accent-insensitive collation. Oracle-confirmed no match_type flag restores accent folding - unlike the case-sensitivity gap, there is no argument that fixes this.");

        yield return new ReadableBlock.Paragraph(RuleDocSite.Url(SarifRuleCatalog.RegexpAccentInsensitiveColumnRuleId));
        yield return new ReadableBlock.Table(
            [WhereHeader, FunctionHeader, ColumnHeader],
            [.. report.Find<RegexpAccentInsensitiveColumnFinding>(nameof(RegexpAccentInsensitiveColumnScanner)).Select(f => new List<string>
            {
                Where(f.SourcePath, f.Line, dynamicSqlCallSite: DynamicSqlCallSiteOf(f), pathBase, f.Confidence),
                f.FunctionName,
                $"{f.TableQualifiedName}.{f.ColumnName}",
            })]);
    }

    private static IEnumerable<ReadableBlock> WeightlessLiteral(ScanReport report, int level, string? pathBase)
    {
        if (report.Find<WeightlessLiteralFinding>(nameof(WeightlessLiteralScanner)).Count == 0)
        {
            yield break;
        }

        yield return new ReadableBlock.Heading(level, $"Comparison literal made of characters with no collation weight ({report.Find<WeightlessLiteralFinding>(nameof(WeightlessLiteralScanner)).Count})");
        yield return new ReadableBlock.Paragraph(
            "A string column is compared with a literal containing characters that carry no sort weight under the column's collation version (every supplementary character such as an emoji under a version 80 collation, plus many other characters). The engine skips them, so the literal also equals the empty string and any other literal made only of such characters.");

        yield return new ReadableBlock.Paragraph(RuleDocSite.Url(SarifRuleCatalog.WeightlessLiteralRuleId));
        yield return new ReadableBlock.Table(
            [WhereHeader, "Comparison", ColumnHeader, "Collation"],
            [.. report.Find<WeightlessLiteralFinding>(nameof(WeightlessLiteralScanner)).Select(f => new List<string>
            {
                Where(f.SourcePath, f.Line, dynamicSqlCallSite: DynamicSqlCallSiteOf(f), pathBase, f.Confidence),
                f.Comparison,
                $"{f.TableQualifiedName}.{f.ColumnName}",
                f.CollationName,
            })]);
    }

    private static IEnumerable<ReadableBlock> StringConcatNull(ScanReport report, int level, string? pathBase)
    {
        if (report.Find<StringConcatNullFinding>(nameof(StringConcatNullScanner)).Count == 0)
        {
            yield break;
        }

        yield return new ReadableBlock.Heading(level, $"+ concatenation of a nullable string column with no NULL guard ({report.Find<StringConcatNullFinding>(nameof(StringConcatNullScanner)).Count})");
        yield return new ReadableBlock.Paragraph(
            "A + concatenation chain includes a nullable string column with no ISNULL/COALESCE guard. Unlike CONCAT(), which treats a NULL operand as empty string, + propagates a single NULL operand to NULL for the whole expression, silently, with no error.");

        yield return new ReadableBlock.Paragraph(RuleDocSite.Url(SarifRuleCatalog.StringConcatNullRuleId));
        yield return new ReadableBlock.Table(
            [WhereHeader, TableHeader, ColumnHeader],
            [.. report.Find<StringConcatNullFinding>(nameof(StringConcatNullScanner)).Select(f => new List<string>
            {
                Where(f.SourcePath, f.Line, dynamicSqlCallSite: DynamicSqlCallSiteOf(f), pathBase, f.Confidence),
                f.TableQualifiedName,
                f.ColumnName,
            })]);
    }

    private static IEnumerable<ReadableBlock> SecurityPredicateIndex(ScanReport report, int level, string? pathBase)
    {
        if (report.Find<SecurityPredicateIndexFinding>(nameof(SecurityPredicateIndexScanner)).Count == 0)
        {
            yield break;
        }

        yield return new ReadableBlock.Heading(level, $"RLS predicate with no supporting index ({report.Find<SecurityPredicateIndexFinding>(nameof(SecurityPredicateIndexScanner)).Count})");
        yield return new ReadableBlock.Paragraph(
            "An enabled Row-Level Security FILTER predicate's own bound column(s) lead no active index on the secured table - the predicate is silently applied to every SELECT/UPDATE/DELETE against this table, so the engine cannot seek and must evaluate it as a residual, per-row filter over a full scan. Oracle-confirmed scan-vs-seek contrast; the checklist's own 'forces single-threaded execution' claim was not reproduced live on this tool's own standing engine build and is deliberately not asserted here.");

        yield return new ReadableBlock.Paragraph(RuleDocSite.Url(SarifRuleCatalog.SecurityPredicateIndexRuleId));
        yield return new ReadableBlock.Table(
            [WhereHeader, TableHeader, "Policy", "Predicate function", "Filtered column(s)", "Index"],
            [.. report.Find<SecurityPredicateIndexFinding>(nameof(SecurityPredicateIndexScanner)).Select(f => new List<string>
            {
                Where(f.SourcePath, f.Line, dynamicSqlCallSite: DynamicSqlCallSiteOf(f), pathBase, f.Confidence),
                f.TableQualifiedName,
                f.PolicyQualifiedName,
                f.PredicateFunctionQualifiedName,
                string.Join(", ", f.FilteredColumns),
                f.ConvertedIndexName is { } index ? $"{index} (column converted to the parameter type)" : "none",
            })]);
    }

    private static IEnumerable<ReadableBlock> MultiReferencedCte(ScanReport report, int level, string? pathBase)
    {
        if (report.Find<MultiReferencedCteFinding>(nameof(MultiReferencedCteScanner)).Count == 0)
        {
            yield break;
        }

        yield return new ReadableBlock.Heading(level, $"Multi-referenced CTEs ({report.Find<MultiReferencedCteFinding>(nameof(MultiReferencedCteScanner)).Count})");
        yield return new ReadableBlock.Paragraph(
            "SQL Server does not materialize a plain CTE once and reuse it - each reference downstream of the WITH clause independently re-runs the CTE's own defining query, confirmed directly against the oracle (a base table's own scan count doubled under a CTE referenced twice). A self-reference inside a recursive CTE's own body is never counted - that's the structurally mandated recursion mechanism, not optional re-invocation.");

        yield return new ReadableBlock.Paragraph(RuleDocSite.Url(SarifRuleCatalog.MultiReferencedCteRuleId));
        yield return new ReadableBlock.Table(
            [WhereHeader, "CTE", "References"],
            [.. report.Find<MultiReferencedCteFinding>(nameof(MultiReferencedCteScanner)).Select(f => new List<string>
            {
                Where(f.SourcePath, f.Line, dynamicSqlCallSite: DynamicSqlCallSiteOf(f), pathBase, f.Confidence),
                f.CteName,
                f.ReferenceCount.ToString(CultureInfo.InvariantCulture),
            })]);
    }

    private static IEnumerable<ReadableBlock> UnparameterizedDynamicSql(ScanReport report, int level, string? pathBase)
    {
        if (report.Find<UnparameterizedDynamicSqlFinding>(DynamicSqlRuleId).Count == 0)
        {
            yield break;
        }

        yield return new ReadableBlock.Heading(level, $"Concatenated values in dynamic SQL ({report.Find<UnparameterizedDynamicSqlFinding>(DynamicSqlRuleId).Count})");
        yield return new ReadableBlock.Paragraph(
            "A value this scanner proved constant (CLAUDE.md's Tier A dynamic-SQL folding) was spliced into an EXEC/sp_executesql call's own SQL text via string concatenation, rather than authored as one fixed literal or passed through sp_executesql's own @params. Every distinct concatenated value compiles its own cached plan - real plan-cache pollution, oracle-confirmed. The 'EXEC(string), sp_executesql available' kind fires only on a genuine EXEC(string)/EXEC(@sql) call site and names the specific fix: switch to sp_executesql and pass the value as a real parameter.");

        foreach (var group in report.Find<UnparameterizedDynamicSqlFinding>(DynamicSqlRuleId).GroupBy(f => f.Kind).OrderBy(g => g.Key))
        {
            var ordered = group.ToList();
            var title = group.Key == UnparameterizedDynamicSqlFindingKind.ExecStringConcatenatesParameterizableValue
                ? "EXEC(string), sp_executesql available"
                : "Concatenated value in constant SQL";
            yield return new ReadableBlock.Heading(level + 1, $"{title} ({ordered.Count})");
            yield return new ReadableBlock.Paragraph(RuleDocSite.Url(SarifRuleCatalog.UnparameterizedDynamicSqlRuleId(group.Key)));
            yield return new ReadableBlock.Table(
                [WhereHeader],
                [.. ordered.Select(f => new List<string>
                {
                    Where(f.SourcePath, f.Line, dynamicSqlCallSite: DynamicSqlCallSiteOf(f), pathBase, f.Confidence),
                })]);
        }
    }

    private static IEnumerable<ReadableBlock> TempTableExecShape(ScanReport report, int level, string? pathBase)
    {
        if (report.Find<TempTableExecShapeFinding>(TempTableExecShapeRuleId).Count == 0)
        {
            yield break;
        }

        yield return new ReadableBlock.Heading(level, $"INSERT INTO #temp EXEC proc shape mismatches ({report.Find<TempTableExecShapeFinding>(TempTableExecShapeRuleId).Count})");
        yield return new ReadableBlock.Paragraph(
            "INSERT INTO #temp EXEC OtherProc binds the executed proc's result set to #temp's own declared columns purely by POSITION, live-verified against the executed proc's real, engine-described shape (sys.dm_exec_describe_first_result_set, compile-only). A column-count mismatch raises a hard runtime error (Msg 213/8164) every time the statement runs. A column-type mismatch at a matching position risks the same class of silent data loss WriteLossFinding already reports for INSERT/UPDATE assignments - live-mode only, since the verdict depends on a real database round trip.");

        foreach (var group in report.Find<TempTableExecShapeFinding>(TempTableExecShapeRuleId).GroupBy(f => f.Kind).OrderBy(g => g.Key))
        {
            var ordered = group.ToList();
            yield return new ReadableBlock.Heading(level + 1, $"Column type mismatch ({ordered.Count})");
            yield return new ReadableBlock.Paragraph(RuleDocSite.Url(SarifRuleCatalog.TempTableExecShapeRuleId(group.Key)));
            yield return new ReadableBlock.Table(
                [WhereHeader, DetailHeader],
                [.. ordered.Select(f => new List<string>
                {
                    Where(f.SourcePath, f.Line, dynamicSqlCallSite: DynamicSqlCallSiteOf(f), pathBase, f.Confidence),
                    $"{f.TempTableQualifiedName} position {f.ColumnPosition} ('{f.ColumnName}', {f.TempColumnTypeDisplay}) <- {f.ExecutedProcQualifiedName} ({f.DescribedColumnTypeDisplay}): {f.WriteLoss}",
                })]);
        }
    }

    private static IEnumerable<ReadableBlock> ExecResultSetsShape(ScanReport report, int level, string? pathBase)
    {
        if (report.Find<ExecResultSetsShapeFinding>(ExecResultSetsShapeRuleId).Count == 0)
        {
            yield break;
        }

        yield return new ReadableBlock.Heading(level, $"EXEC ... WITH RESULT SETS shape mismatches ({report.Find<ExecResultSetsShapeFinding>(ExecResultSetsShapeRuleId).Count})");
        yield return new ReadableBlock.Paragraph(
            "EXEC OtherProc WITH RESULT SETS ((...)) binds the executed proc's result set to the clause's own declared columns purely by POSITION, live-verified against the executed proc's real, engine-described shape (sys.dm_exec_describe_first_result_set, compile-only). A column-count mismatch raises a hard runtime error (Msg 11537) every time the statement runs. A column-type mismatch at a matching position risks the same class of silent data loss WriteLossFinding already reports for INSERT/UPDATE assignments - live-mode only, since the verdict depends on a real database round trip.");

        foreach (var group in report.Find<ExecResultSetsShapeFinding>(ExecResultSetsShapeRuleId).GroupBy(f => f.Kind).OrderBy(g => g.Key))
        {
            var ordered = group.ToList();
            yield return new ReadableBlock.Heading(level + 1, $"Column type mismatch ({ordered.Count})");
            yield return new ReadableBlock.Paragraph(RuleDocSite.Url(SarifRuleCatalog.ExecResultSetsShapeRuleId(group.Key)));
            yield return new ReadableBlock.Table(
                [WhereHeader, DetailHeader],
                [.. ordered.Select(f => new List<string>
                {
                    Where(f.SourcePath, f.Line, dynamicSqlCallSite: DynamicSqlCallSiteOf(f), pathBase, f.Confidence),
                    $"{f.ExecutedProcQualifiedName} WITH RESULT SETS position {f.ColumnPosition} ('{f.ColumnName}', {f.DeclaredColumnTypeDisplay}) <- described ({f.DescribedColumnTypeDisplay}): {f.WriteLoss}",
                })]);
        }
    }

    private static IEnumerable<ReadableBlock> SelfReferencingDml(ScanReport report, int level, string? pathBase)
    {
        if (report.Find<SelfReferencingDmlFinding>(nameof(SelfReferencingDmlScanner)).Count == 0)
        {
            yield break;
        }

        yield return new ReadableBlock.Heading(level, $"Self-referencing DML - Halloween Protection risk ({report.Find<SelfReferencingDmlFinding>(nameof(SelfReferencingDmlScanner)).Count})");
        yield return new ReadableBlock.Paragraph(
            "An INSERT/UPDATE/DELETE/MERGE whose own read side (a self-join, a WHERE/SET subquery, or a view over the same base table) also names the exact table it writes to. The engine must isolate the read side from the write side, which in the common shapes costs extra defensive plan work an otherwise-identical statement reading a different table never pays - a LogicalOp=\"Eager Spool\" for INSERT/DELETE, an extra Sort operator for UPDATE ... FROM self-joins and MERGE - unless the chosen plan already reads the table through a blocking operator such as a hash build. A performance-cost finding, not a correctness one - the result is identical either way.");

        yield return new ReadableBlock.Paragraph(RuleDocSite.Url(SarifRuleCatalog.SelfReferencingDmlRuleId));
        yield return new ReadableBlock.Table(
            [WhereHeader, "Statement", TargetHeader, DetailHeader],
            [.. report.Find<SelfReferencingDmlFinding>(nameof(SelfReferencingDmlScanner)).Select(f => new List<string>
            {
                Where(f.SourcePath, f.Line, dynamicSqlCallSite: DynamicSqlCallSiteOf(f), pathBase, f.Confidence),
                f.StatementKind,
                f.TargetTableQualifiedName,
                (f.Kind == SelfReferencingDmlFindingKind.ThroughView
                    ? $"read side reaches the target through view '{f.ReadSideQualifiedName}'"
                    : "read side names the target table directly")
                    + f.PlanProtection switch
                    {
                        Optimizer.Engine.HalloweenOutcome.EagerSpool => "; the plan adds an Eager Spool",
                        Optimizer.Engine.HalloweenOutcome.BlockingOperator => "; a blocking operator already in the plan protects the read",
                        Optimizer.Engine.HalloweenOutcome.NoProtectionNeeded => "; the plan needs no protective operator",
                        _ => string.Empty,
                    },
            })]);
    }

    private static IEnumerable<ReadableBlock> TemporalTableHistoryIndexGap(ScanReport report, int level, string? pathBase)
    {
        if (report.Find<TemporalTableHistoryIndexGapFinding>(nameof(TemporalTableHistoryIndexGapScanner)).Count == 0)
        {
            yield break;
        }

        yield return new ReadableBlock.Heading(level, $"Temporal table history-side index gaps ({report.Find<TemporalTableHistoryIndexGapFinding>(nameof(TemporalTableHistoryIndexGapScanner)).Count})");
        yield return new ReadableBlock.Paragraph(
            "A system-versioned temporal table's CURRENT side carries a nonclustered index with no index on its HISTORY side led by the same key columns in the same order. FOR SYSTEM_TIME AS OF/BETWEEN rewrites to a UNION ALL of the two tables - oracle-confirmed directly (real seeded data, UPDATE STATISTICS ... WITH FULLSCAN on both sides): a predicate that seeks the current-table branch via this index cannot seek the history table on those columns when the gap exists (a full scan for ALL, a period-range seek for AS OF), and seeks both branches once a matching index is added. PRIMARY KEY/UNIQUE-constraint indexes on the current side are never compared - the engine itself refuses either constraint on a temporal history table (Msg 13558/13583), so flagging them would be a guaranteed-always-fire signal with no possible fix.");

        yield return new ReadableBlock.Paragraph(RuleDocSite.Url(SarifRuleCatalog.TemporalTableHistoryIndexGapRuleId));
        yield return new ReadableBlock.Table(
            [WhereHeader, "Current table", "History table", IndexHeader, "Key columns"],
            [.. report.Find<TemporalTableHistoryIndexGapFinding>(nameof(TemporalTableHistoryIndexGapScanner)).Select(f => new List<string>
            {
                Where(f.SourcePath, f.Line, dynamicSqlCallSite: DynamicSqlCallSiteOf(f), pathBase, f.Confidence),
                f.CurrentTableQualifiedName,
                f.HistoryTableQualifiedName,
                f.CurrentIndexName ?? "(unnamed)",
                string.Join(", ", f.KeyColumns),
            })]);
    }

    private static IEnumerable<ReadableBlock> WindowFrame(ScanReport report, int level, string? pathBase)
    {
        if (report.Find<WindowFrameFinding>(nameof(WindowFrameScanner)).Count == 0)
        {
            yield break;
        }

        yield return new ReadableBlock.Heading(level, $"Window-function frames that spool to tempdb ({report.Find<WindowFrameFinding>(nameof(WindowFrameScanner)).Count})");
        yield return new ReadableBlock.Paragraph(
            "A RANGE frame, written or implied by ORDER BY with no frame clause, and a ROWS frame reaching 9999 or more rows back or 10000 or more rows ahead make the Window Spool use a tempdb worktable instead of memory.");

        foreach (var group in report.Find<WindowFrameFinding>(nameof(WindowFrameScanner)).GroupBy(f => f.Kind).OrderBy(g => g.Key))
        {
            var ordered = group.ToList();
            var title = group.Key switch
            {
                WindowFrameFindingKind.ImplicitDefaultRangeFrame => "Implicit default (RANGE)",
                WindowFrameFindingKind.ExplicitRangeFrame => "Explicit RANGE",
                _ => "Large ROWS frame",
            };
            yield return new ReadableBlock.Heading(level + 1, $"{title} ({ordered.Count})");
            yield return new ReadableBlock.Paragraph(RuleDocSite.Url(SarifRuleCatalog.WindowFrameRuleId(group.Key)));
            yield return new ReadableBlock.Table(
                [WhereHeader],
                [.. ordered.Select(f => new List<string>
                {
                    Where(f.SourcePath, f.Line, dynamicSqlCallSite: DynamicSqlCallSiteOf(f), pathBase, f.Confidence),
                })]);
        }
    }

    private static IEnumerable<ReadableBlock> BoundedStringBuiltinTruncation(ScanReport report, int level, string? pathBase)
    {
        if (report.Find<BoundedStringBuiltinTruncationFinding>(nameof(BoundedStringBuiltinTruncationScanner)).Count == 0)
        {
            yield break;
        }

        yield return new ReadableBlock.Heading(level, $"REPLICATE/REPLACE/SPACE constant-provable result truncation ({report.Find<BoundedStringBuiltinTruncationFinding>(nameof(BoundedStringBuiltinTruncationScanner)).Count})");
        yield return new ReadableBlock.Paragraph(
            "A REPLICATE/REPLACE call's non-MAX-typed first argument, or a SPACE call's requested count, constant-folds to a result over the function's fixed byte cap (8000 for VARCHAR, 4000 for NVARCHAR) - oracle-confirmed the excess is silently truncated away, with no error.");

        foreach (var group in report.Find<BoundedStringBuiltinTruncationFinding>(nameof(BoundedStringBuiltinTruncationScanner)).GroupBy(f => f.Kind).OrderBy(g => g.Key))
        {
            var ordered = group.ToList();
            yield return new ReadableBlock.Heading(level + 1, $"{HumanizeKindName(group.Key.ToString())} ({ordered.Count})");
            yield return new ReadableBlock.Paragraph(RuleDocSite.Url(SarifRuleCatalog.BoundedStringBuiltinTruncationRuleId(group.Key)));
            yield return new ReadableBlock.Table(
                [WhereHeader, FunctionHeader, "Computed length", "Cap"],
                [.. ordered.Select(f => new List<string>
                {
                    Where(f.SourcePath, f.Line, dynamicSqlCallSite: DynamicSqlCallSiteOf(f), pathBase, f.Confidence),
                    f.FunctionName,
                    f.ComputedLength.ToString(CultureInfo.InvariantCulture),
                    f.CapBytes.ToString(CultureInfo.InvariantCulture),
                })]);
        }
    }

    private static IEnumerable<ReadableBlock> ViewOrdering(ScanReport report, int level, string? pathBase)
    {
        if (report.Find<ViewOrderingFinding>(nameof(ViewOrderingScanner)).Count == 0)
        {
            yield break;
        }

        yield return new ReadableBlock.Heading(level, $"View/inline TVF ordering not guaranteed ({report.Find<ViewOrderingFinding>(nameof(ViewOrderingScanner)).Count})");
        yield return new ReadableBlock.Paragraph(
            "A view/inline TVF's own outermost query uses TOP/OFFSET ... ORDER BY - T-SQL requires TOP/OFFSET/FOR XML for ORDER BY to appear in a view at all, but the resulting order is never guaranteed to a consumer that doesn't apply its own ORDER BY. TOP (100) PERCENT is the provably meaningless case (100 PERCENT never excludes a row, oracle-confirmed the order is silently discarded); a genuinely row-limiting TOP(N)/OFFSET is a legitimate use whose final output order is still unguaranteed, oracle-observed to sometimes appear ordered only by plan-shape coincidence.");

        foreach (var group in report.Find<ViewOrderingFinding>(nameof(ViewOrderingScanner)).GroupBy(f => f.Kind).OrderBy(g => g.Key))
        {
            var ordered = group.ToList();
            var title = group.Key == ViewOrderingFindingKind.TopPercentOrderByNeverLimits ? "TOP (100) PERCENT (no-op)" : "TOP(N)/OFFSET (order not guaranteed)";
            yield return new ReadableBlock.Heading(level + 1, $"{title} ({ordered.Count})");
            yield return new ReadableBlock.Paragraph(RuleDocSite.Url(SarifRuleCatalog.ViewOrderingRuleId(group.Key)));
            yield return new ReadableBlock.Table(
                [WhereHeader, ObjectHeader],
                [.. ordered.Select(f => new List<string>
                {
                    Where(f.SourcePath, f.Line, dynamicSqlCallSite: DynamicSqlCallSiteOf(f), pathBase, f.Confidence),
                    f.ObjectQualifiedName,
                })]);
        }
    }

    private static IEnumerable<ReadableBlock> TransactionHygiene(ScanReport report, int level, string? pathBase)
    {
        if (report.Find<TransactionHygieneFinding>(nameof(TransactionHygieneScanner)).Count == 0)
        {
            yield break;
        }

        yield return new ReadableBlock.Heading(level, $"Transaction hygiene ({report.Find<TransactionHygieneFinding>(nameof(TransactionHygieneScanner)).Count})");

        foreach (var group in report.Find<TransactionHygieneFinding>(nameof(TransactionHygieneScanner)).GroupBy(f => f.Kind).OrderBy(g => g.Key))
        {
            var ordered = group.ToList();
            var (title, paragraph, columns) = (
                "Unresolved implicit transaction",
                "SET IMPLICIT_TRANSACTIONS ON silently opens a transaction ahead of the next INSERT/UPDATE/DELETE/MERGE/TRUNCATE/SELECT (with a FROM)/CREATE/ALTER/DROP/GRANT/REVOKE/OPEN CURSOR/FETCH CURSOR with no matching BEGIN TRANSACTION - a RETURN/THROW, or the natural end of the module body, on some statically reachable path with no intervening COMMIT/ROLLBACK leaves @@TRANCOUNT elevated by one the instant the procedure returns, same as an unresolved explicit BEGIN TRANSACTION.",
                new[] { "Implicit transaction opened at", "Unresolved at" });

            yield return new ReadableBlock.Heading(level + 1, $"{title} ({ordered.Count})");
            yield return new ReadableBlock.Paragraph(paragraph);
            yield return new ReadableBlock.Paragraph(RuleDocSite.Url(SarifRuleCatalog.TransactionHygieneRuleId(group.Key)));
            yield return new ReadableBlock.Table(
                columns,
                [.. ordered.Select(f => new List<string>
                {
                    Where(f.SourcePath, f.BeginTransactionLine, dynamicSqlCallSite: DynamicSqlCallSiteOf(f), pathBase, f.Confidence),
                    $"{f.SourcePath}:{f.UnresolvedExitLine}",
                })]);
        }
    }

    private static IEnumerable<ReadableBlock> MissingStatistics(ScanReport report, int level, string? pathBase)
    {
        if (report.Find<MissingStatisticsFinding>(nameof(MissingStatisticsScanner)).Count == 0)
        {
            yield break;
        }

        yield return new ReadableBlock.Heading(level, $"Predicate columns with no applicable statistic, auto-create disabled ({report.Find<MissingStatisticsFinding>(nameof(MissingStatisticsScanner)).Count})");
        yield return new ReadableBlock.Paragraph(
            "A resolved predicate column has no covering statistic (single-column, or leading key of a multi-column statistic) on its table, and the connected database has AUTO_CREATE_STATISTICS turned off - the engine cannot create one on its own for this predicate.");

        yield return new ReadableBlock.Paragraph(RuleDocSite.Url(SarifRuleCatalog.MissingStatisticsRuleId));
        yield return new ReadableBlock.Table(
            [WhereHeader, TableHeader, ColumnHeader],
            [.. report.Find<MissingStatisticsFinding>(nameof(MissingStatisticsScanner)).Select(f => new List<string>
            {
                Where(f.SourcePath, f.Line, dynamicSqlCallSite: DynamicSqlCallSiteOf(f), pathBase, f.Confidence),
                f.TableQualifiedName,
                f.ColumnName,
            })]);
    }

    private static IEnumerable<ReadableBlock> CompositeIndexLeadingColumn(ScanReport report, int level, string? pathBase)
    {
        if (report.Find<CompositeIndexLeadingColumnFinding>(nameof(CompositeIndexLeadingColumnScanner)).Count == 0)
        {
            yield break;
        }

        yield return new ReadableBlock.Heading(level, $"Composite index leading-column violations ({report.Find<CompositeIndexLeadingColumnFinding>(nameof(CompositeIndexLeadingColumnScanner)).Count})");
        yield return new ReadableBlock.Paragraph(
            "A real composite index's leading key column is never bound anywhere in this statement, while the query genuinely constrains one of that index's later key columns - the index is a single B-tree keyed first by its leading column, so this specific index cannot be seek-used for this predicate at all. Only fires when no other usable index on the table leads with the same violating column either, so this is not an index-recommendation or an overall-query-is-slow claim - just \"this query cannot seek this index\".");

        yield return new ReadableBlock.Paragraph(RuleDocSite.Url(SarifRuleCatalog.CompositeIndexLeadingColumnRuleId));
        yield return new ReadableBlock.Paragraph(
            "A hash index is usable only when every one of its key columns is compared for equality, so an unconstrained key column at any position leaves it unused.");
        yield return new ReadableBlock.Paragraph(RuleDocSite.Url(SarifRuleCatalog.HashIndexKeyPartlyBoundRuleId));
        yield return new ReadableBlock.Table(
            [WhereHeader, TableHeader, IndexHeader, "Key columns", "Unconstrained columns", "Constrained column"],
            [.. report.Find<CompositeIndexLeadingColumnFinding>(nameof(CompositeIndexLeadingColumnScanner)).Select(f => new List<string>
            {
                Where(f.SourcePath, f.Line, dynamicSqlCallSite: DynamicSqlCallSiteOf(f), pathBase, f.Confidence),
                f.TableQualifiedName,
                f.IndexName ?? "(unnamed)",
                string.Join(", ", f.IndexKeyColumns),
                f.UnboundHashKeyColumns is { } unbound ? string.Join(", ", unbound) : f.IndexKeyColumns[0],
                $"{f.ViolatingColumnName} (position {f.ViolatingColumnPosition})",
            })]);
    }

    private static IEnumerable<ReadableBlock> LaterKeyPredicatesResidual(ScanReport report, int level, string? pathBase)
    {
        var findings = report.Find<LaterKeyPredicatesResidualFinding>(nameof(LaterKeyPredicatesResidualScanner));
        if (findings.Count == 0)
        {
            yield break;
        }

        yield return new ReadableBlock.Heading(level, $"Later key predicates that become residual ({findings.Count})");
        yield return new ReadableBlock.Paragraph(
            "A seek on a composite index stops at the first key column that cannot extend it: a column stored in the opposite sort direction after a list of several values, or any column after a range. Predicates on the later key columns then show as residual predicates in the plan, checked against every row the seek reads instead of narrowing it. Only reported when no other index on the table reaches a longer seek for the same predicates.");

        yield return new ReadableBlock.Paragraph(RuleDocSite.Url(SarifRuleCatalog.LaterKeyPredicatesResidualRuleId));
        yield return new ReadableBlock.Table(
            [WhereHeader, TableHeader, IndexHeader, "Key columns", "Seek ends at", "Residual predicates on"],
            [.. findings.Select(f => new List<string>
            {
                Where(f.SourcePath, f.Line, dynamicSqlCallSite: DynamicSqlCallSiteOf(f), pathBase, f.Confidence),
                f.TableQualifiedName,
                f.IndexName ?? "(unnamed)",
                f.KeyColumnsWithDirection,
                f.CauseColumnName,
                string.Join(", ", f.ResidualColumnNames),
            })]);
    }

    private static IEnumerable<ReadableBlock> IndexHint(ScanReport report, int level, string? pathBase)
    {
        if (report.Find<IndexHintFinding>(nameof(IndexHintScanner)).Count == 0)
        {
            yield break;
        }

        yield return new ReadableBlock.Heading(level, $"INDEX hints naming a non-seekable index ({report.Find<IndexHintFinding>(nameof(IndexHintScanner)).Count})");
        yield return new ReadableBlock.Paragraph(
            "An INDEX(...) table hint forces a real index whose own leading key column is never bound anywhere in the statement (oracle-confirmed to degrade the forced access path to a full index scan, since the hint requires this specific index rather than merely suggesting it).");

        foreach (var group in report.Find<IndexHintFinding>(nameof(IndexHintScanner)).GroupBy(f => f.Kind).OrderBy(g => g.Key))
        {
            var ordered = group.ToList();
            yield return new ReadableBlock.Heading(level + 1, $"Leading column never bound ({ordered.Count})");
            yield return new ReadableBlock.Paragraph(RuleDocSite.Url(SarifRuleCatalog.IndexHintRuleId(group.Key)));
            yield return new ReadableBlock.Table(
                [WhereHeader, TableHeader, "Hinted index", "Problem"],
                [.. ordered.Select(f => new List<string>
                {
                    Where(f.SourcePath, f.Line, dynamicSqlCallSite: DynamicSqlCallSiteOf(f), pathBase, f.Confidence),
                    f.TableQualifiedName,
                    f.HintedIndexName,
                    $"Leading column {f.LeadingColumnName} never bound",
                })]);
        }
    }

    private static IEnumerable<ReadableBlock> DateFirstDependentWeekFunction(ScanReport report, int level, string? pathBase)
    {
        var findings = report.Find<DateFirstDependentWeekFunctionFinding>(nameof(DateFirstDependentWeekFunctionScanner));
        if (findings.Count == 0)
        {
            yield break;
        }

        yield return new ReadableBlock.Heading(level, $"Week function that depends on the session DATEFIRST ({findings.Count})");
        yield return new ReadableBlock.Paragraph(
            "DATEPART with the weekday part, or DATETRUNC with the week part, returns a value that depends on the session's DATEFIRST, which the connection's language sets and the module's own text never fixes. The same date yields a different weekday number, or a different week start, for callers on a different language.");

        yield return new ReadableBlock.Paragraph(RuleDocSite.Url(SarifRuleCatalog.DateFirstDependentWeekFunctionRuleId));
        yield return new ReadableBlock.Table(
            ["Function", "Date part", WhereHeader],
            [.. findings.Select(f => new List<string>
            {
                f.FunctionName,
                f.DatePart,
                Where(f.SourcePath, f.Line, dynamicSqlCallSite: DynamicSqlCallSiteOf(f), pathBase, f.Confidence),
            })]);
    }

    private static IEnumerable<ReadableBlock> AmbiguousDateLiteralConversion(ScanReport report, int level, string? pathBase)
    {
        if (report.Find<AmbiguousDateLiteralConversionFinding>(nameof(AmbiguousDateLiteralConversionScanner)).Count == 0)
        {
            yield break;
        }

        yield return new ReadableBlock.Heading(level, $"Ambiguous date literal cast/converted with no explicit style ({report.Find<AmbiguousDateLiteralConversionFinding>(nameof(AmbiguousDateLiteralConversionScanner)).Count})");
        yield return new ReadableBlock.Paragraph(
            "A string literal that becomes a date or time value - by CAST, TRY_CAST or style-less CONVERT, by comparison with or assignment to a date/time column or variable, or as a procedure or date function argument - is one where both the day and month positions parse as valid month numbers - oracle-confirmed the identical literal resolves to a different real date depending purely on the session's own DATEFORMAT/LANGUAGE, with no SET DATEFORMAT statement required anywhere in this module.");

        yield return new ReadableBlock.Paragraph(RuleDocSite.Url(SarifRuleCatalog.AmbiguousDateLiteralConversionRuleId));
        yield return new ReadableBlock.Table(
            ["Literal", WhereHeader],
            [.. report.Find<AmbiguousDateLiteralConversionFinding>(nameof(AmbiguousDateLiteralConversionScanner)).Select(f => new List<string>
            {
                f.LiteralText,
                Where(f.SourcePath, f.Line, dynamicSqlCallSite: DynamicSqlCallSiteOf(f), pathBase, f.Confidence),
            })]);
    }

    private static IEnumerable<ReadableBlock> CartesianJoin(ScanReport report, int level, string? pathBase)
    {
        if (report.Find<CartesianJoinFinding>(nameof(CartesianJoinScanner)).Count == 0)
        {
            yield break;
        }

        yield return new ReadableBlock.Heading(level, $"Cartesian and always-false joins ({report.Find<CartesianJoinFinding>(nameof(CartesianJoinScanner)).Count})");
        yield return new ReadableBlock.Paragraph(
            "A comma-join or explicit CROSS JOIN with no predicate anywhere in the statement - no ON clause, no WHERE clause - connecting the two tables at all is a true cartesian product, distinct from the shipped partial-composite-FK-join rule (which fires when a join predicate exists but is incomplete). An INNER JOIN whose own ON predicate provably never evaluates to TRUE is the complementary defect: instead of matching too many rows, the join can never match any.");

        foreach (var group in report.Find<CartesianJoinFinding>(nameof(CartesianJoinScanner)).GroupBy(f => f.Kind).OrderBy(g => g.Key))
        {
            var ordered = group.ToList();
            var title = group.Key switch
            {
                CartesianJoinKind.ExplicitCrossJoin => "Explicit CROSS JOIN",
                CartesianJoinKind.NullTestArmLeavesNoJoinKey => "Join keys compared only inside an OR with an IS NULL arm",
                CartesianJoinKind.AlwaysFalseInnerJoinPredicate => "INNER JOIN with an always-false ON predicate",
                CartesianJoinKind.JoinPredicateEmptyWithWhereClause => "INNER JOIN whose ON predicate contradicts the WHERE clause",
                _ => "Legacy comma-join",
            };
            yield return new ReadableBlock.Heading(level + 1, $"{title} ({ordered.Count})");
            yield return new ReadableBlock.Paragraph(RuleDocSite.Url(SarifRuleCatalog.CartesianJoinRuleId(group.Key)));
            yield return new ReadableBlock.Table(
                [WhereHeader, "First table", "Second table"],
                [.. ordered.Select(f => new List<string>
                {
                    Where(f.SourcePath, f.Line, dynamicSqlCallSite: DynamicSqlCallSiteOf(f), pathBase, f.Confidence),
                    f.FirstTableQualifiedName,
                    f.SecondTableQualifiedName,
                })]);
        }
    }

    private static IEnumerable<ReadableBlock> TruncateSwallowed(ScanReport report, int level, string? pathBase)
    {
        if (report.Find<TruncateSwallowedFinding>(nameof(TruncateSwallowedScanner)).Count == 0)
        {
            yield break;
        }

        yield return new ReadableBlock.Heading(level, $"TRUNCATE swallowed by an empty/non-rethrowing CATCH ({report.Find<TruncateSwallowedFinding>(nameof(TruncateSwallowedScanner)).Count})");
        yield return new ReadableBlock.Paragraph(
            "TRUNCATE TABLE sits inside a TRY block whose CATCH never THROWs/RAISERRORs - oracle-confirmed a real TRUNCATE failure (e.g. a foreign key reference from another table, enabled or not, Msg 4712) is silently swallowed here, with execution continuing as if it had succeeded and no error reaching the caller.");

        yield return new ReadableBlock.Paragraph(RuleDocSite.Url(SarifRuleCatalog.TruncateSwallowedRuleId));
        yield return new ReadableBlock.Table(
            [WhereHeader],
            [.. report.Find<TruncateSwallowedFinding>(nameof(TruncateSwallowedScanner)).Select(f => new List<string>
            {
                Where(f.SourcePath, f.Line, dynamicSqlCallSite: DynamicSqlCallSiteOf(f), pathBase, f.Confidence),
            })]);
    }

    private static IEnumerable<ReadableBlock> UnindexedTempTableUsage(ScanReport report, int level, string? pathBase)
    {
        if (report.Find<UnindexedTempTableUsageFinding>(nameof(UnindexedTempTableUsageScanner)).Count == 0)
        {
            yield break;
        }

        yield return new ReadableBlock.Heading(level, $"Unindexed SELECT INTO temp table usage ({report.Find<UnindexedTempTableUsageFinding>(nameof(UnindexedTempTableUsageScanner)).Count})");
        yield return new ReadableBlock.Paragraph(
            "A SELECT...INTO #temp table is later joined or filtered by a WHERE predicate in the same batch/procedure scope, but no index was ever created on it - oracle-confirmed the temp table is read in full (Table Scan, or an Index Spool built over a full Table Scan when the predicate is correlated to an outer row) because no stored index exists to seek.");

        foreach (var group in report.Find<UnindexedTempTableUsageFinding>(nameof(UnindexedTempTableUsageScanner)).GroupBy(f => f.Kind).OrderBy(g => g.Key))
        {
            var ordered = group.ToList();
            var title = group.Key == UnindexedTempTableUsageKind.JoinOperand ? "JOIN operand" : "Filtered in WHERE";
            yield return new ReadableBlock.Heading(level + 1, $"{title} ({ordered.Count})");
            yield return new ReadableBlock.Paragraph(RuleDocSite.Url(SarifRuleCatalog.UnindexedTempTableUsageRuleId(group.Key)));
            yield return new ReadableBlock.Table(
                [WhereHeader, "Temp table"],
                [.. ordered.Select(f => new List<string>
                {
                    Where(f.SourcePath, f.UsageLine, dynamicSqlCallSite: DynamicSqlCallSiteOf(f), pathBase, f.Confidence),
                    f.TempTableQualifiedName,
                })]);
        }
    }

    private static IEnumerable<ReadableBlock> OutputParameter(ScanReport report, int level, string? pathBase)
    {
        if (report.Find<OutputParameterFinding>(nameof(OutputParameterScanner)).Count == 0)
        {
            yield break;
        }

        yield return new ReadableBlock.Heading(level, $"Unassigned OUTPUT parameters ({report.Find<OutputParameterFinding>(nameof(OutputParameterScanner)).Count})");
        yield return new ReadableBlock.Paragraph(
            "An OUTPUT parameter is not assigned on some statically reachable path - oracle-confirmed a caller's own variable keeps the value it held before the call on that path (not reset to NULL; when the parameter's type is narrower than the caller's variable the value is first cut or rounded to the parameter's type), so a reused caller variable can silently carry stale data from a previous, unrelated call.");

        yield return new ReadableBlock.Paragraph(RuleDocSite.Url(SarifRuleCatalog.OutputParameterRuleId));
        yield return new ReadableBlock.Table(
            ["Procedure at", ParameterHeader, "Unresolved at"],
            [.. report.Find<OutputParameterFinding>(nameof(OutputParameterScanner)).Select(f => new List<string>
            {
                Where(f.SourcePath, f.ProcedureLine, dynamicSqlCallSite: DynamicSqlCallSiteOf(f), pathBase, f.Confidence),
                f.ParameterName,
                $"{f.SourcePath}:{f.UnresolvedExitLine}",
            })]);
    }

    private static IEnumerable<ReadableBlock> DatabaseConfiguration(ScanReport report, int level)
    {
        if (report.Find<DatabaseConfigurationFinding>(DatabaseConfigurationRuleId).Count == 0)
        {
            yield break;
        }

        yield return new ReadableBlock.Heading(level, $"Database-level configuration flags ({report.Find<DatabaseConfigurationFinding>(DatabaseConfigurationRuleId).Count})");
        yield return new ReadableBlock.Paragraph(
            "Read once per scan run directly from sys.databases/sys.database_query_store_options - a database-granularity fact, not a per-module one. PAGE_VERIFY/AUTO_CLOSE/TARGET_RECOVERY_TIME/AUTO_CREATE_STATISTICS/AUTO_UPDATE_STATISTICS/compatibility level (compared against the connected engine instance's own current default, read live from the model system database) are well-established anti-patterns; the two Query Store flags are informational since whether Query Store should be on is a real operational choice.");

        foreach (var group in report.Find<DatabaseConfigurationFinding>(DatabaseConfigurationRuleId).GroupBy(f => f.Kind).OrderBy(g => g.Key))
        {
            var ordered = group.ToList();
            yield return new ReadableBlock.Heading(level + 1, $"{HumanizeKindName(group.Key.ToString())} ({ordered.Count})");
            yield return new ReadableBlock.Paragraph(RuleDocSite.Url(SarifRuleCatalog.DatabaseConfigurationRuleId(group.Key)));
            yield return new ReadableBlock.Table(
                ["Database", "Flag"],
                [.. ordered.Select(f => new List<string>
                {
                    f.DatabaseName,
                    DatabaseConfigurationFlagLabel(f),
                })]);
        }
    }

    private static string DatabaseConfigurationFlagLabel(DatabaseConfigurationFinding finding) => finding.Kind switch
    {
        DatabaseConfigurationFindingKind.AutoCloseOn => "AUTO_CLOSE = ON",
        DatabaseConfigurationFindingKind.AutoCreateStatisticsOff => "AUTO_CREATE_STATISTICS = OFF",
        DatabaseConfigurationFindingKind.AutoUpdateStatisticsOff => "AUTO_UPDATE_STATISTICS = OFF",
        DatabaseConfigurationFindingKind.SpatialPersistedComputedColumnDisabledOnCompatibilityLevelChange => $"{finding.AffectedObjectName} disabled at compatibility level {finding.TargetCompatibilityLevel} ({finding.Dependency})",
        _ => finding.Kind.ToString(),
    };

    private static IEnumerable<ReadableBlock> PartialCompositeForeignKeyJoin(ScanReport report, int level, string? pathBase)
    {
        if (report.Find<PartialCompositeForeignKeyJoinFinding>(nameof(PartialCompositeForeignKeyJoinScanner)).Count == 0)
        {
            yield break;
        }

        yield return new ReadableBlock.Heading(level, $"JOINs matching part of a composite foreign key ({report.Find<PartialCompositeForeignKeyJoinFinding>(nameof(PartialCompositeForeignKeyJoinScanner)).Count})");
        yield return new ReadableBlock.Paragraph(
            "A CORRECTNESS and plan defect, not a lost seek: this join equates some but not all of a real composite foreign key's column pairs, and the omitted column(s) are not covered anywhere else in the statement - a parent row can match more than one child row than the declared relationship allows, silently multiplying rows through the join. Reported at MEDIUM confidence by default: a narrower join can be a genuine, deliberate fan-out (e.g. joining every historical revision), which static analysis alone cannot always tell apart from a forgotten column - review each one rather than treating it as a certain bug.");

        yield return new ReadableBlock.Paragraph(RuleDocSite.Url(SarifRuleCatalog.PartialCompositeForeignKeyJoinRuleId));
        yield return new ReadableBlock.Table(
            [WhereHeader, ConstraintHeader, "Tables", "Matched columns", "Missing columns"],
            [.. report.Find<PartialCompositeForeignKeyJoinFinding>(nameof(PartialCompositeForeignKeyJoinScanner)).Select(f => new List<string>
            {
                Where(f.SourcePath, f.Line, dynamicSqlCallSite: DynamicSqlCallSiteOf(f), pathBase, f.Confidence),
                f.ConstraintName,
                $"{f.ParentTableQualifiedName} -> {f.ReferencedTableQualifiedName}",
                string.Join(", ", f.MatchedColumnPairs.Select(p => $"{p.ParentColumnName}={p.ReferencedColumnName}")),
                string.Join(", ", f.MissingColumnPairs.Select(p => $"{p.ParentColumnName}={p.ReferencedColumnName}")),
            })]);
    }

    private static IEnumerable<ReadableBlock> OuterJoinPredicateCollapse(ScanReport report, int level, string? pathBase)
    {
        if (report.Find<OuterJoinPredicateCollapseFinding>(nameof(OuterJoinPredicateCollapseScanner)).Count == 0)
        {
            yield break;
        }

        yield return new ReadableBlock.Heading(level, $"OUTER JOIN predicates that collapse to an INNER JOIN ({report.Find<OuterJoinPredicateCollapseFinding>(nameof(OuterJoinPredicateCollapseScanner)).Count})");
        yield return new ReadableBlock.Paragraph(
            "A WHERE-clause predicate rejects NULL on a column from an OUTER JOIN's null-supplying side, with no OR ... IS NULL guard anywhere in the same AND-conjunct - every row where the join found no match has that column NULL, so the predicate discards it, silently making the OUTER JOIN behave exactly like an INNER JOIN.");

        yield return new ReadableBlock.Paragraph(RuleDocSite.Url(SarifRuleCatalog.OuterJoinPredicateCollapseRuleId));
        yield return new ReadableBlock.Table(
            [WhereHeader, "Join kind", TableHeader, ColumnHeader],
            [.. report.Find<OuterJoinPredicateCollapseFinding>(nameof(OuterJoinPredicateCollapseScanner)).Select(f => new List<string>
            {
                Where(f.SourcePath, f.Line, dynamicSqlCallSite: DynamicSqlCallSiteOf(f), pathBase, f.Confidence),
                f.Kind switch
                {
                    OuterJoinPredicateCollapseKind.LeftOuterJoin => "LEFT OUTER JOIN",
                    OuterJoinPredicateCollapseKind.RightOuterJoin => "RIGHT OUTER JOIN",
                    _ => "FULL OUTER JOIN",
                },
                f.NullSupplyingTableQualifiedName,
                f.ColumnName,
            })]);
    }

    private static IEnumerable<ReadableBlock> OrAcrossColumns(ScanReport report, int level, string? pathBase)
    {
        var findings = report.Find<OrAcrossColumnsFinding>(nameof(OrAcrossColumnsScanner));
        if (findings.Count == 0)
        {
            yield break;
        }

        yield return new ReadableBlock.Heading(level, $"OR across different columns of one table with an outer reference ({findings.Count})");
        yield return new ReadableBlock.Paragraph(
            "An OR compares different indexed columns of one base table, at least one arm against a column of another table, in a JOIN condition, a CROSS APPLY subquery or a correlated EXISTS subquery. With the OR reading another table the engine does not seek one index per arm: it scans the table under a Table Spool and re-tests the OR for every outer row.");

        yield return new ReadableBlock.Paragraph(RuleDocSite.Url(SarifRuleCatalog.OrAcrossColumnsWithOuterReferenceRuleId));
        yield return new ReadableBlock.Table(
            [WhereHeader, "Location", TableHeader, "Arm columns"],
            [.. findings.Select(f => new List<string>
            {
                Where(f.SourcePath, f.Line, dynamicSqlCallSite: DynamicSqlCallSiteOf(f), pathBase, f.Confidence),
                f.Form.Label(),
                f.TableQualifiedName,
                string.Join(", ", f.ArmColumns),
            })]);
    }

    private static IEnumerable<ReadableBlock> WindowPartitionVariable(ScanReport report, int level, string? pathBase)
    {
        var findings = report.Find<WindowPartitionVariableFinding>(nameof(WindowPartitionVariableScanner));
        if (findings.Count == 0)
        {
            yield break;
        }

        yield return new ReadableBlock.Heading(level, $"Variable filter on a window PARTITION BY column below compatibility level 160 ({findings.Count})");
        yield return new ReadableBlock.Paragraph(
            "A query filters the output of a derived table or CTE that computes a window function with a variable or parameter on a column every window function partitions by. Below compatibility level 160 the engine does not push that filter below the window function, so the index on the column is not seeked and every row is numbered first.");

        yield return new ReadableBlock.Paragraph(RuleDocSite.Url(SarifRuleCatalog.WindowPartitionVariableBelowCompat160RuleId));
        yield return new ReadableBlock.Table(
            [WhereHeader, TableHeader, ColumnHeader, "Variable", "Compatibility level"],
            [.. findings.Select(f => new List<string>
            {
                Where(f.SourcePath, f.Line, dynamicSqlCallSite: DynamicSqlCallSiteOf(f), pathBase, f.Confidence),
                f.TableQualifiedName,
                f.PartitionColumn,
                f.VariableName,
                f.CompatibilityLevel.ToString(System.Globalization.CultureInfo.InvariantCulture),
            })]);
    }

    private static IEnumerable<ReadableBlock> SetOption(ScanReport report, int level, string? pathBase)
    {
        if (report.Find<SetOptionFinding>(nameof(SetOptionScanner)).Count == 0)
        {
            yield break;
        }

        yield return new ReadableBlock.Heading(level, $"SET options silently disabling a filtered index/indexed view ({report.Find<SetOptionFinding>(nameof(SetOptionScanner)).Count})");
        yield return new ReadableBlock.Paragraph(
            "QUOTED_IDENTIFIER OFF, ANSI_NULLS OFF, SET NUMERIC_ROUNDABORT ON, SET ANSI_WARNINGS OFF, and SET CONCAT_NULL_YIELDS_NULL OFF each independently make a filtered index or an indexed view unusable by the optimizer, silently falling back to a base-table/heap scan - none shows up in the query text as anything resembling a predicate, so the plan consequence is invisible at the call site. Oracle-confirmed directly (real seeded data, both a filtered index and an indexed view). Only reported when this module's own body directly references an indexed view, has a statement whose WHERE clause restates every conjunct of a filtered index's filter on that table, or compares a computed column that leads an index (a filtered index is only usable for a query that implies its filter, so a module that never restates it loses nothing) - see each row's own touched object. SET ARITHABORT OFF was investigated and deliberately excluded: oracle-probed directly, it changed neither plan at all on this engine version/edition, contradicting the checklist's original premise that lumped all six options together.");

        foreach (var group in report.Find<SetOptionFinding>(nameof(SetOptionScanner))
            .GroupBy(f => f.Kind)
            .OrderBy(g => g.Key))
        {
            var ordered = group.OrderBy(f => f.SourcePath, StringComparer.Ordinal).ThenBy(f => f.Line).ThenBy(f => f.Column).ToList();

            yield return new ReadableBlock.Heading(level + 1, $"{SetOptionTitle(group.Key)} ({ordered.Count})");
            yield return new ReadableBlock.Paragraph(RuleDocSite.Url(SarifRuleCatalog.SetOptionRuleId(group.Key)));
            yield return new ReadableBlock.Table(
                [WhereHeader, ModuleHeader, "Touched object", "Kind"],
                [.. ordered.Select(f => new List<string>
                {
                    Where(f.SourcePath, f.Line, dynamicSqlCallSite: DynamicSqlCallSiteOf(f), pathBase, f.Confidence),
                    f.ModuleQualifiedName,
                    DescribeTouchedObject(f.TouchedObjectQualifiedName, f.TouchedIndexName),
                    SetOptionFeatureKind(f),
                })]);
        }
    }

    private static string DescribeTouchedObject(string? qualifiedName, string? indexName)
    {
        if (qualifiedName is null)
        {
            return UnknownDisplay;
        }

        return indexName is { } idx ? $"{qualifiedName}.{idx}" : qualifiedName;
    }

    private static string SetOptionFeatureKind(SetOptionFinding finding)
    {
        var indexKind = finding.TouchedIsComputedColumnIndex ? "computed column index" : "filtered index";
        return finding.TouchedIsIndexedView ? "indexed view" : indexKind;
    }

    private static string SetOptionTitle(SetOptionFindingKind kind) => kind switch
    {
        SetOptionFindingKind.QuotedIdentifierOffBlocksIndexedFeature => "Module compiled under QUOTED_IDENTIFIER OFF",
        SetOptionFindingKind.AnsiNullsOffBlocksIndexedFeature => "Module compiled under ANSI_NULLS OFF",
        SetOptionFindingKind.NumericRoundabortOnBlocksIndexedFeature => "SET NUMERIC_ROUNDABORT ON",
        SetOptionFindingKind.AnsiWarningsOffBlocksIndexedFeature => "SET ANSI_WARNINGS OFF",
        SetOptionFindingKind.ConcatNullYieldsNullOffBlocksIndexedFeature => "SET CONCAT_NULL_YIELDS_NULL OFF",
        SetOptionFindingKind.AnsiPaddingOffBlocksIndexedFeature => "SET ANSI_PADDING OFF",
        _ => throw new ArgumentOutOfRangeException(nameof(kind), kind, "Unhandled SetOptionFindingKind."),
    };

    private static string ScalarUdfTitle(ScalarUdfFindingKind kind) => kind switch
    {
        ScalarUdfFindingKind.PredicateInvocation => "Called in a predicate (non-sargable, per-row)",
        ScalarUdfFindingKind.NestedUnderViewOrTvf => "Reached through a view/iTVF layer",
        ScalarUdfFindingKind.SchemaDependency => "Called from a computed column/DEFAULT/CHECK constraint",
        ScalarUdfFindingKind.ProjectionInvocation => "Called outside a predicate (per-row, sargability unaffected)",
        _ => throw new ArgumentOutOfRangeException(nameof(kind), kind, "Unhandled ScalarUdfFindingKind."),
    };

    private static string ScalarUdfInlineabilityDisplay(ScalarUdfFinding finding) => finding.Inlineability switch
    {
        ScalarUdfInlineability.Inlineable => "yes (2019+ FROID)",
        ScalarUdfInlineability.NotInlineable => "no",
        _ => UnknownDisplay,
    };

    private static string ScalarUdfDetail(ScalarUdfFinding finding)
    {
        var parts = new List<string>();
        if (finding.InlineabilityBlocker is { Length: > 0 } blocker)
        {
            parts.Add(blocker);
        }

        if (finding.ConstantArgumentsNotFolded)
        {
            parts.Add("non-schemabound, literal arguments not constant-folded");
        }

        if (finding.UdfKind == ScalarUdfKind.Clr && finding.ClrDataAccess is { } dataAccess)
        {
            parts.Add(dataAccess ? "CLR, data access" : "CLR, no data access");
        }

        return parts.Count == 0 ? finding.ReferenceFragmentText ?? "-" : string.Join("; ", parts);
    }

    private static IEnumerable<ReadableBlock> DynamicSql(ScanReport report, int level, string? pathBase, ReadableVerbosity verbosity)
    {
        var unresolved = report.DynamicSqlCallSites
            .Where(f => f.Outcome != DynamicSqlOutcome.AnalyzedLiteral)
            .ToList();

        if (unresolved.Count == 0)
        {
            yield break;
        }

        var summary = report.DynamicSqlSummary;
        yield return new ReadableBlock.Heading(level, $"Dynamic SQL not fully analyzed ({unresolved.Count})");
        yield return new ReadableBlock.Paragraph(
            $"{summary.AnalyzedCount} of {Count(summary.TotalCallSites, "dynamic SQL call site")} had a provably-constant argument and were analyzed like ordinary SQL. " +
            "The rest are listed here rather than counted as clean: whatever wasn't examined - the whole argument, or (for a partially-analyzed site) just the elided fragment - is never silently assumed safe.");

        if (verbosity == ReadableVerbosity.Brief)
        {
            yield return BriefPointer(unresolved.Count, "call site");
            yield break;
        }

        foreach (var group in unresolved.GroupBy(f => f.Outcome).OrderBy(g => g.Key))
        {
            var ordered = group.ToList();
            yield return new ReadableBlock.Heading(level + 1, $"{DynamicSqlOutcomeLabel(group.Key)} ({ordered.Count})");
            yield return new ReadableBlock.Table(
                [WhereHeader, "Reason"],
                [.. ordered.Select(f => new List<string>
                {
                    Where(f.SourcePath, f.Line, null, pathBase),
                    f.Reason ?? "-",
                })]);
        }
    }

    private static string DynamicSqlOutcomeLabel(DynamicSqlOutcome outcome) => outcome switch
    {
        DynamicSqlOutcome.InnerParseFailed => "constant, but did not parse as T-SQL",
        DynamicSqlOutcome.PartiallyAnalyzed => "partially analyzed - an unresolvable fragment was elided",
        _ => "not provably constant",
    };

    private static IEnumerable<ReadableBlock> ParseFailures(ScanReport report, int level, string? pathBase, ReadableVerbosity verbosity)
    {
        var failed = report.ParseHealth.Files.Where(f => f.Errors.Count > 0).ToList();
        if (failed.Count == 0)
        {
            yield break;
        }

        yield return new ReadableBlock.Heading(level, $"Files with parse errors ({failed.Count})");
        yield return new ReadableBlock.Paragraph(
            "A batch containing a syntax error is dropped, not the whole file, so these files still contributed whatever else they contained. What the failing batches held was never analyzed - if the rate here is high, the files are likely not T-SQL at all.");

        if (verbosity == ReadableVerbosity.Brief)
        {
            yield return BriefPointer(failed.Count, "file");
            yield break;
        }

        yield return new ReadableBlock.Table(
            ["File", "Errors", "Batches kept", "First error"],
            [.. failed.Select(f => new List<string>
            {
                Relative(f.Path, pathBase),
                f.Errors.Count.ToString(CultureInfo.InvariantCulture),
                f.BatchCount.ToString(CultureInfo.InvariantCulture),
                $"line {f.Errors[0].Line.ToString(CultureInfo.InvariantCulture)}: {f.Errors[0].Message}",
            })]);
    }

    private static IEnumerable<ReadableBlock> UnanalyzedObjects(ScanReport report, int level, string? pathBase, ReadableVerbosity verbosity)
    {
        var unanalyzed = report.ParseHealth.Files.SelectMany(f => f.UnanalyzedBatches).ToList();
        if (unanalyzed.Count == 0)
        {
            yield break;
        }

        yield return new ReadableBlock.Heading(level, $"Unanalyzed objects - dropped batches ({unanalyzed.Count})");
        yield return new ReadableBlock.Paragraph(
            "Each of these batches failed to parse and was dropped entirely (see \"Files with parse errors\" above) - the object it was defining, if any, received zero analysis. This is a coverage gap, not a finding: an object listed here was never examined, not confirmed clean.");

        if (verbosity == ReadableVerbosity.Brief)
        {
            yield return BriefPointer(unanalyzed.Count, "unanalyzed object");
            yield break;
        }

        yield return new ReadableBlock.Table(
            [WhereHeader, "Kind", ObjectHeader],
            [.. unanalyzed.Select(u => new List<string>
            {
                Where(u.SourcePath, u.StartLine, null, pathBase),
                UnanalyzedObjectKindLabel(u.Kind),
                u.ObjectName ?? "(unidentified)",
            })]);
    }

    private static string UnanalyzedObjectKindLabel(UnanalyzedObjectKind kind) => kind switch
    {
        UnanalyzedObjectKind.Procedure => "procedure",
        UnanalyzedObjectKind.View => "view",
        UnanalyzedObjectKind.Function => "function",
        UnanalyzedObjectKind.Trigger => "trigger",
        UnanalyzedObjectKind.Table => "table",
        _ => "unidentified",
    };

    private static IEnumerable<ReadableBlock> SkippedConstructs(ScanReport report, int level)
    {
        var summary = report.SkippedConstructSummary;
        if (summary.TotalCount == 0)
        {
            yield break;
        }

        yield return new ReadableBlock.Heading(level, $"Constructs skipped as out of scope ({summary.TotalCount})");
        yield return new ReadableBlock.Paragraph(
            "Parsed, recognised, and deliberately not analyzed. They are neither findings nor evidence of cleanliness - they are the part of the scanned SQL this tool does not claim to cover.");
        yield return new ReadableBlock.Table(
            ["Construct", "Pass", "Count"],
            [.. report.SkippedConstructs
                .GroupBy(s => (s.ConstructKind, s.Pass))
                .OrderByDescending(g => g.Count())
                .ThenBy(g => g.Key.ConstructKind, StringComparer.Ordinal)
                .Select(g => new List<string>
                {
                    g.Key.ConstructKind,
                    DescribePass(g.Key.Pass),
                    g.Count().ToString(CultureInfo.InvariantCulture),
                })]);
    }

    private static string DescribePass(AnalysisPass pass) => pass switch
    {
        AnalysisPass.Catalog => "catalog",
        AnalysisPass.Lineage => "lineage",
        _ => "predicates",
    };

    private static string HumanizeKindName(string kindName)
    {
        var words = new System.Text.StringBuilder();
        for (var i = 0; i < kindName.Length; i++)
        {
            var c = kindName[i];
            if (i > 0 && char.IsUpper(c) && char.IsLower(kindName[i - 1]))
            {
                words.Append(' ');
            }

            words.Append(i == 0 ? char.ToUpperInvariant(c) : char.ToLowerInvariant(c));
        }

        return words.ToString();
    }

    private static SourceSpan? DynamicSqlCallSiteOf(IFinding finding) => (finding as IRelocatableFinding)?.DynamicSqlCallSite;

    private static string Where(string sourcePath, int line, SourceSpan? dynamicSqlCallSite, string? pathBase, FindingConfidence confidence = FindingConfidence.High)
    {
        var location = $"{Relative(sourcePath, pathBase)}:{line.ToString(CultureInfo.InvariantCulture)}";

        var withCallSite = dynamicSqlCallSite is { } span && (span.SourcePath != sourcePath || span.Line != line)
            ? $"{location} (in dynamic SQL run at {Relative(span.SourcePath, pathBase)}:{span.Line.ToString(CultureInfo.InvariantCulture)})"
            : location;

        return confidence == FindingConfidence.High ? withCallSite : $"{withCallSite} [{confidence.ToString().ToUpperInvariant()} CONFIDENCE]";
    }

    private static string Relative(string path, string? pathBase)
    {
        if (string.IsNullOrEmpty(pathBase))
        {
            return path;
        }

        var normalizedBase = pathBase.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        if (normalizedBase.Length == 0 || !path.StartsWith(normalizedBase, StringComparison.Ordinal))
        {
            return path;
        }

        var remainder = path[normalizedBase.Length..];
        return remainder.Length > 0 && (remainder[0] == Path.DirectorySeparatorChar || remainder[0] == Path.AltDirectorySeparatorChar)
            ? remainder[1..]
            : path;
    }

    private static string DescribeTransformationSite(TransformationSite site, string? pathBase) =>
        site.SourcePath is null
            ? site.Description
            : $"{site.Description} at {Relative(site.SourcePath, pathBase)}:{site.Line.ToString(CultureInfo.InvariantCulture)}";

    private static string DescribeType(SqlType? type) => type?.ToString() ?? UnknownDisplay;

    private static string DescribeOperand(PredicateOperand operand) => operand switch
    {
        PredicateOperand.Column column => $"{column.TableQualifiedName}.{column.ColumnName} ({DescribeType(column.Type)})",
        PredicateOperand.Value { IsLiteral: true, LiteralText: { } text } value => $"{text} ({DescribeType(value.Type)})",
        PredicateOperand.Value value => DescribeType(value.Type),
        _ => UnknownDisplay,
    };

    private static string DescribeOrigin(PredicateOperand.Column column, string? pathBase)
    {
        if (column.Depth == 0)
        {
            return "direct table predicate";
        }

        var layers = column.Depth == 1 ? "1 view layer" : $"{column.Depth.ToString(CultureInfo.InvariantCulture)} view layers";
        string via;
        if (column.ImmediateRelationQualifiedName is { } relation)
        {
            var columnSuffix = column.ImmediateColumnName is { } name ? $".{name}" : string.Empty;
            via = $" via {relation}{columnSuffix}";
        }
        else
        {
            via = string.Empty;
        }

        var origin = ProvenanceOrigin(column.Provenance) is { } site
            ? $", introduced at {Relative(site.Path, pathBase)}:{site.Line.ToString(CultureInfo.InvariantCulture)}"
            : string.Empty;

        return $"{layers}{via}{origin}";
    }

    private static (string Path, int Line)? ProvenanceOrigin(ColumnProvenance provenance) => provenance switch
    {
        ColumnProvenance.Cast { OriginSourcePath: { } path } cast => (path, cast.OriginLine),
        ColumnProvenance.Cast cast => ProvenanceOrigin(cast.Inner),
        ColumnProvenance.Expression { OriginSourcePath: { } path } expression => (path, expression.OriginLine),
        ColumnProvenance.Expression expression => expression.Inputs.Select(ProvenanceOrigin).FirstOrDefault(o => o is not null),
        ColumnProvenance.Union union => union.Branches.Select(ProvenanceOrigin).FirstOrDefault(o => o is not null),
        _ => null,
    };

    internal static string Percent(double rate) =>
        $"{(rate * 100).ToString("0.0", CultureInfo.InvariantCulture)}%";

    private static string Count(int value, string noun) =>
        $"{value.ToString(CultureInfo.InvariantCulture)} {noun}{(value == 1 ? string.Empty : "s")}";
}
