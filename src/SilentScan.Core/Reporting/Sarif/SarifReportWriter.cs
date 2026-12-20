using System.Text.Json;
using System.Text.Json.Serialization;
using SilentScan.Core.Catalog;
using SilentScan.Core.Lineage;
using SilentScan.Core.Parsing;
using SilentScan.Core.Predicates;
using SilentScan.Core.Rules;

namespace SilentScan.Core.Reporting.Sarif;

public static class SarifReportWriter
{
    private const string ToolName = "SilentScan";

    private static readonly string ToolVersion =
        typeof(SarifReportWriter).Assembly.GetName().Version?.ToString() ?? "0.0.0";

    private const string LevelError = "error";
    private const string LevelWarning = "warning";
    private const string LevelNote = "note";
    private const string TopLevelBatchCallerLabel = "a top-level batch";

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    public static IReadOnlySet<string> CollectRuleIds(ScanReport report) =>
        BuildResults(report).Select(r => r.RuleId).ToHashSet(StringComparer.Ordinal);

    public static string Write(
        ScanReport report,
        IReadOnlyList<string>? coverageGaps = null,
        CompatibilityMigrationAdvisory? migrationAdvisory = null)
    {
        var results = BuildResults(report);
        if (migrationAdvisory is not null)
        {
            results.AddRange(BuildMigrationAdvisoryResults(migrationAdvisory));
        }

        var notifications = BuildParseHealthNotifications(report.ParseHealth);
        notifications.AddRange((coverageGaps ?? []).Select(gap => new SarifNotification(new SarifMessage(gap), LevelWarning, [])));
        notifications.AddRange(BuildSkippedConstructNotifications(report.SkippedConstructSummary));
        notifications.AddRange(BuildDynamicSqlNotifications(report.DynamicSqlSummary));
        notifications.AddRange(BuildTypedPredicateNotifications(report.TypedPredicateSummary));

        var hasParseIssues = report.ParseHealth.Files.Any(f => f.Errors.Count > 0 || f.UnanalyzedBatches.Count > 0);
        var executionSuccessful = !hasParseIssues && report.SkippedConstructSummary.TotalCount == 0 && coverageGaps is not { Count: > 0 };
        var invocation = new SarifInvocation(executionSuccessful, notifications);

        var log = new SarifLog(
            "https://raw.githubusercontent.com/oasis-tcs/sarif-spec/master/Schemata/sarif-schema-2.1.0.json",
            "2.1.0",
            [new SarifRun(new SarifTool(new SarifDriver(ToolName, ToolVersion, InformationUri: RuleDocSite.IndexUrl, SarifRuleCatalog.AllRules)), results, [invocation])]);

        return JsonSerializer.Serialize(log, JsonOptions);
    }

    private static List<SarifResult> BuildResults(ScanReport report)
    {
        var results = new List<SarifResult>();
        results.AddRange(report.Find<SargabilityFinding>("NonSargablePredicateScanner").Select(ToResult));
        results.AddRange(report.Find<TypedPredicateFinding>(nameof(TypedPredicateExtractor)).Where(f => f.Verdict is not (Verdict.Unknown or Verdict.OperandClash)).Select(ToResult));
        results.AddRange(report.Find<ExpressionDerivedFinding>(nameof(TypedPredicateExtractor)).Select(ToResult));
        results.AddRange(report.Find<WriteLossFinding>(nameof(TypedPredicateExtractor)).Select(ToResult));
        results.AddRange(report.Find<TvfFenceFinding>("TvfFenceScanner").Select(ToResult));
        results.AddRange(report.Find<ScalarUdfFinding>("ScalarUdfScanner").Select(ToResult));
        results.AddRange(report.Find<AnsiPaddingOffColumnFinding>("AnsiPaddingOffColumnScanner").Select(ToResult));
        results.AddRange(report.Find<ProcCallArgumentMismatchFinding>("ProcCallArgumentMismatchScanner").Select(ToResult));
        results.AddRange(report.Find<TvfCallArgumentMismatchFinding>("TvfCallArgumentMismatchScanner").Select(ToResult));
        results.AddRange(report.Find<ProcCallTableValuedArgumentMismatchFinding>("ProcCallTableValuedArgumentMismatchScanner").Select(ToResult));
        results.AddRange(report.Find<SpExecuteSqlParameterMismatchFinding>("SpExecuteSqlParameterMismatchScanner").Select(ToResult));
        results.AddRange(report.Find<TemporalBoundaryPrecisionFinding>("NonSargablePredicateScanner").Select(ToResult));
        results.AddRange(report.Find<MaxTypedColumnFinding>("MaxTypedColumnScanner").Select(ToResult));
        results.AddRange(report.Find<UnderLengthParameterFinding>(nameof(TypedPredicateExtractor)).Select(ToResult));
        results.AddRange(report.Find<AnsiPaddingMismatchFinding>(nameof(TypedPredicateExtractor)).Select(ToResult));
        results.AddRange(report.Find<CatchAllPredicateFinding>("CatchAllPredicateScanner").Select(ToResult));
        results.AddRange(report.Find<LocalVariablePredicateFinding>(nameof(TypedPredicateExtractor)).Select(ToResult));
        results.AddRange(report.Find<FilteredIndexParameterMismatchFinding>(nameof(TypedPredicateExtractor)).Select(ToResult));
        results.AddRange(report.Find<NotInNullableSubqueryFinding>("NotInNullableSubqueryScanner").Select(ToResult));
        results.AddRange(report.Find<NonUniqueUpdateSourceFinding>("NonUniqueUpdateSourceScanner").Select(ToResult));
        results.AddRange(report.Find<ForcedSerialFinding>("ForcedSerialScanner").Select(ToResult));
        results.AddRange(report.Find<UntrustedConstraintFinding>("UntrustedConstraintScanner").Select(ToResult));
        results.AddRange(report.Find<MultiReferencedCteFinding>("MultiReferencedCteScanner").Select(ToResult));
        results.AddRange(report.Find<UnparameterizedDynamicSqlFinding>("DynamicSqlScanner").Select(ToResult));
        results.AddRange(report.Find<TempTableExecShapeFinding>("TempTableExecShapeScanner").Select(ToResult));
        results.AddRange(report.Find<ExecResultSetsShapeFinding>("ExecResultSetsShapeScanner").Select(ToResult));
        results.AddRange(report.Find<SelfReferencingDmlFinding>("SelfReferencingDmlScanner").Select(ToResult));
        results.AddRange(report.Find<PartialCompositeForeignKeyJoinFinding>("PartialCompositeForeignKeyJoinScanner").Select(ToResult));
        results.AddRange(report.Find<OuterJoinPredicateCollapseFinding>(nameof(OuterJoinPredicateCollapseScanner)).Select(ToResult));
        results.AddRange(report.Find<OrAcrossColumnsFinding>(nameof(OrAcrossColumnsScanner)).Select(ToResult));
        results.AddRange(report.Find<WindowPartitionVariableFinding>(nameof(WindowPartitionVariableScanner)).Select(ToResult));
        results.AddRange(report.Find<SetOptionFinding>("SetOptionScanner").Select(ToResult));
        results.AddRange(report.Find<TemporalTableHistoryIndexGapFinding>("TemporalTableHistoryIndexGapScanner").Select(ToResult));
        results.AddRange(report.Find<WindowFrameFinding>("WindowFrameScanner").Select(ToResult));
        results.AddRange(report.Find<BoundedStringBuiltinTruncationFinding>("BoundedStringBuiltinTruncationScanner").Select(ToResult));
        results.AddRange(report.Find<ViewOrderingFinding>("ViewOrderingScanner").Select(ToResult));
        results.AddRange(report.Find<TransactionHygieneFinding>("TransactionHygieneScanner").Select(ToResult));
        results.AddRange(report.Find<CompositeIndexLeadingColumnFinding>("CompositeIndexLeadingColumnScanner").Select(ToResult));
        results.AddRange(report.Find<LaterKeyPredicatesResidualFinding>("LaterKeyPredicatesResidualScanner").Select(ToResult));
        results.AddRange(report.Find<IndexHintFinding>("IndexHintScanner").Select(ToResult));
        results.AddRange(report.Find<AmbiguousDateLiteralConversionFinding>("AmbiguousDateLiteralConversionScanner").Select(ToResult));
        results.AddRange(report.Find<DateFirstDependentWeekFunctionFinding>("DateFirstDependentWeekFunctionScanner").Select(ToResult));
        results.AddRange(report.Find<CartesianJoinFinding>("CartesianJoinScanner").Select(ToResult));
        results.AddRange(report.Find<TruncateSwallowedFinding>("TruncateSwallowedScanner").Select(ToResult));
        results.AddRange(report.Find<UnindexedTempTableUsageFinding>("UnindexedTempTableUsageScanner").Select(ToResult));
        results.AddRange(report.Find<OutputParameterFinding>("OutputParameterScanner").Select(ToResult));
        results.AddRange(report.Find<DatabaseConfigurationFinding>("DatabaseConfigurationScanner").Select(ToResult));
        results.AddRange(report.Find<ParameterReassignmentPredicateFinding>("ParameterReassignmentPredicateScanner").Select(ToResult));
        results.AddRange(report.Find<DeprecatedSyntaxFinding>("DeprecatedSyntaxScanner").Select(ToResult));
        results.AddRange(report.Find<ControlFlowRiskFinding>("ControlFlowRiskScanner").Select(ToResult));
        results.AddRange(report.Find<IndexDesignFinding>("IndexDesignScanner").Select(ToResult));
        results.AddRange(report.Find<ForcedParameterizationFinding>("ForcedParameterizationScanner").Select(ToResult));
        results.AddRange(report.Find<FloatEqualityFinding>("FloatEqualityPredicateScanner").Select(ToResult));
        results.AddRange(report.Find<DateTimeEqualityFinding>("DateTimeEqualityScanner").Select(ToResult));
        results.AddRange(report.Find<LevelSemanticsFinding>("LevelSemanticsScanner").Select(ToResult));
        results.AddRange(report.Find<CompatibilityPerformanceFinding>("CompatibilityPerformanceScanner").Select(ToResult));
        results.AddRange(report.Find<ExactApproximateComparisonFinding>("ExactApproximateComparisonScanner").Select(ToResult));
        results.AddRange(report.Find<FloatOrderDependentAggregateFinding>("FloatOrderDependentAggregateScanner").Select(ToResult));
        results.AddRange(report.Find<IsNullReplacementValueTruncationFinding>("IsNullReplacementValueTruncationScanner").Select(ToResult));
        results.AddRange(report.Find<DynamicDataMaskingFinding>(nameof(DynamicDataMaskingScanner)).Select(ToResult));
        results.AddRange(report.Find<MemoryOptimizedSchemaOnlyDurabilityFinding>("MemoryOptimizedSchemaOnlyDurabilityScanner").Select(ToResult));
        results.AddRange(report.Find<QueryAntiPatternFinding>("QueryAntiPatternScanner").Select(ToResult));
        results.AddRange(report.Find<IndexCoverageFinding>("IndexCoverageScanner").Select(ToResult));
        results.AddRange(report.Find<TriggerCorrectnessFinding>("TriggerCorrectnessScanner").Select(ToResult));
        results.AddRange(report.Find<CheckConstraintFinding>("CheckConstraintScanner").Select(ToResult));
        results.AddRange(report.Find<CheckConstraintPredicateContradictionFinding>(nameof(CheckConstraintPredicateContradictionScanner)).Select(ToResult));
        results.AddRange(report.Find<StaleSelectStarViewFinding>("StaleSelectStarViewScanner").Select(ToResult));
        results.AddRange(report.Find<BareTopNoOrderByFinding>("BareTopNoOrderByScanner").Select(ToResult));
        results.AddRange(report.Find<OrderByCollationTertiaryKeyFinding>("OrderByCollationTertiaryKeyScanner").Select(ToResult));
        results.AddRange(report.Find<VariableAccumulationOrderByExpressionFinding>("VariableAccumulationOrderByExpressionScanner").Select(ToResult));
        results.AddRange(report.Find<StringAggMissingOrderFinding>("StringAggMissingOrderScanner").Select(ToResult));
        results.AddRange(report.Find<ForXmlPathMissingOrderFinding>("ForXmlPathMissingOrderScanner").Select(ToResult));
        results.AddRange(report.Find<ForXmlAutoMissingOrderFinding>("ForXmlAutoMissingOrderScanner").Select(ToResult));
        results.AddRange(report.Find<ModuleIgnoredSetOptionFinding>("ModuleIgnoredSetOptionScanner").Select(ToResult));
        results.AddRange(report.Find<JsonArrayAggMissingOrderFinding>("JsonArrayAggMissingOrderScanner").Select(ToResult));
        results.AddRange(report.Find<JsonObjectDuplicateKeyFinding>("JsonObjectDuplicateKeyScanner").Select(ToResult));
        results.AddRange(report.Find<JsonPathCaseCollisionFinding>("JsonPathCaseCollisionScanner").Select(ToResult));
        results.AddRange(report.Find<JsonObjectKeyNotSupportedFinding>("JsonObjectKeyNotSupportedScanner").Select(ToResult));
        results.AddRange(report.Find<JsonReturningFloatRoundedFinding>("JsonReturningFloatRoundedScanner").Select(ToResult));
        results.AddRange(report.Find<EditDistanceCappedComparisonFinding>("EditDistanceCappedComparisonScanner").Select(ToResult));
        results.AddRange(report.Find<EditDistanceMultiByteVarcharFinding>("EditDistanceMultiByteVarcharScanner").Select(ToResult));
        results.AddRange(report.Find<UnistrUnpairedSurrogateFinding>("UnistrUnpairedSurrogateScanner").Select(ToResult));
        results.AddRange(report.Find<RegexpReplaceBackreferenceFinding>("RegexpReplaceBackreferenceScanner").Select(ToResult));
        results.AddRange(report.Find<RegexpDefaultCaseSensitiveOnCiColumnFinding>("RegexpDefaultCaseSensitiveOnCiColumnScanner").Select(ToResult));
        results.AddRange(report.Find<RegexpAccentInsensitiveColumnFinding>("RegexpAccentInsensitiveColumnScanner").Select(ToResult));
        results.AddRange(report.Find<WeightlessLiteralFinding>("WeightlessLiteralScanner").Select(ToResult));
        results.AddRange(report.Find<StringConcatNullFinding>("StringConcatNullScanner").Select(ToResult));
        results.AddRange(report.Find<SecurityPredicateIndexFinding>("SecurityPredicateIndexScanner").Select(ToResult));
        results.AddRange(report.Find<MissingStatisticsFinding>("MissingStatisticsScanner").Select(ToResult));

        return AnnotateDynamicSqlOrigins(results, report);
    }

    private static IEnumerable<SarifResult> BuildMigrationAdvisoryResults(CompatibilityMigrationAdvisory advisory)
    {
        foreach (var change in advisory.SilentResultChanges)
        {
            var level = change.Confidence == FindingConfidence.High ? LevelError : LevelNote;
            yield return new SarifResult(
                SarifRuleCatalog.RuleId(change.RuleId, change.Confidence),
                level,
                new SarifMessage($"Migration silent result change ({advisory.CurrentCompatibilityLevel?.ToString(System.Globalization.CultureInfo.InvariantCulture) ?? "unknown"} -> {advisory.TargetCompatibilityLevel}): {change.Summary}"),
                [ToLocation(change.SourcePath, change.Line, change.Column)]);
        }

        foreach (var introduced in advisory.Introduced)
        {
            var level = introduced.Confidence == FindingConfidence.High ? LevelWarning : LevelNote;
            var targetEstimator = advisory.TargetLegacyCardinalityEstimation ? "legacy CE" : "default CE";
            var targetLabel = advisory.CurrentCompatibilityLevel == advisory.TargetCompatibilityLevel
                ? $"target (compat {advisory.TargetCompatibilityLevel}, {targetEstimator})"
                : $"target compatibility level {advisory.TargetCompatibilityLevel}";
            yield return new SarifResult(
                SarifRuleCatalog.RuleId(introduced.RuleId, introduced.Confidence),
                level,
                new SarifMessage($"Introduced at {targetLabel}: {introduced.Summary}"),
                [ToLocation(introduced.SourcePath, introduced.Line, introduced.Column)]);
        }

        foreach (var regression in advisory.PlanAssessments.Where(a => a.Verdict == SilentScan.Core.Optimizer.Migration.PlanMigrationVerdict.Regression))
        {
            yield return new SarifResult(
                SarifRuleCatalog.MigrationPlanRegressionRuleId,
                LevelWarning,
                new SarifMessage(regression.Summary),
                [ToLocation(regression.SourcePath, regression.Line, regression.Column)]);
        }
    }

    private static List<SarifNotification> BuildParseHealthNotifications(ParseHealthReport parseHealth)
    {
        var notifications = new List<SarifNotification>();

        foreach (var file in parseHealth.Files)
        {
            foreach (var error in file.Errors)
            {
                notifications.Add(new SarifNotification(
                    new SarifMessage($"Parse error in '{file.Path}': {error.Message}"),
                    LevelWarning,
                    [ToLocation(file.Path, error.Line, error.Column)]));
            }

            foreach (var unanalyzed in file.UnanalyzedBatches)
            {
                var what = unanalyzed.ObjectName is { } name
                    ? $"{DescribeUnanalyzedKind(unanalyzed.Kind)} '{name}'"
                    : "an unidentified object";
                notifications.Add(new SarifNotification(
                    new SarifMessage($"Batch in '{file.Path}' failed to parse and was dropped - {what} received zero analysis."),
                    LevelWarning,
                    [ToLocation(file.Path, unanalyzed.StartLine, startColumn: null)]));
            }
        }

        return notifications;
    }

    private static List<SarifNotification> BuildSkippedConstructNotifications(SkippedConstructSummary summary)
    {
        if (summary.TotalCount == 0)
        {
            return [];
        }

        var breakdown = string.Join(", ", summary.CountsByConstructKind
            .OrderByDescending(kv => kv.Value)
            .ThenBy(kv => kv.Key, StringComparer.Ordinal)
            .Select(kv => $"{kv.Key}: {kv.Value}"));

        return [new SarifNotification(
            new SarifMessage($"{summary.TotalCount} construct(s) skipped during analysis ({breakdown}) - findings that would have come from these constructs are not represented in this report."),
            LevelWarning)];
    }

    private static List<SarifNotification> BuildDynamicSqlNotifications(DynamicSqlSummary summary)
    {
        var unanalyzedCount = summary.UnanalyzableCount + summary.InnerParseFailedCount + summary.PartiallyAnalyzedCount;
        if (unanalyzedCount == 0)
        {
            return [];
        }

        return [new SarifNotification(
            new SarifMessage($"{unanalyzedCount} of {summary.TotalCallSites} dynamic-SQL call site(s) could not be fully analyzed ({summary.UnanalyzableCount} unanalyzable, {summary.InnerParseFailedCount} inner-parse-failed, {summary.PartiallyAnalyzedCount} partially analyzed) - predicates inside those statements are not represented in this report."),
            LevelWarning)];
    }

    private static List<SarifNotification> BuildTypedPredicateNotifications(TypedPredicateSummary summary)
    {
        if (summary.UnknownCount == 0)
        {
            return [];
        }

        return [new SarifNotification(
            new SarifMessage($"{summary.UnknownCount} of {summary.TotalClassified} classified predicate(s) could not be resolved to a seek/scan verdict - their sargability is unknown, not confirmed clean."),
            LevelNote)];
    }

    private static SarifLocation ToLocation(string sourcePath, int line, int? startColumn) =>
        new(new SarifPhysicalLocation(new SarifArtifactLocation(ToUri(sourcePath)), new SarifRegion(line, startColumn)));

    private static string DescribeUnanalyzedKind(UnanalyzedObjectKind kind) => kind switch
    {
        UnanalyzedObjectKind.Procedure => "procedure",
        UnanalyzedObjectKind.View => "view",
        UnanalyzedObjectKind.Function => "function",
        UnanalyzedObjectKind.Trigger => "trigger",
        UnanalyzedObjectKind.Table => "table",
        _ => "object",
    };

    private static SarifResult ToResult(SargabilityFinding finding)
    {
        var ruleId = SarifRuleCatalog.RuleId(SarifRuleCatalog.Tier1RuleId(finding.Kind), finding.Confidence);

        var detail = finding.Detail is null ? string.Empty : $" ({finding.Detail})";
        if (finding.Kind == SargabilityFindingKind.PartitionedViewMemberEliminationLost)
        {
            var viewMessage = $"Column '{finding.ColumnName}' of the partitioned view '{finding.TableQualifiedName}' is wrapped{detail}, so the plan reads every member table.{DynamicSqlOriginNote(finding.DynamicSqlCallSite)}";
            return BuildResult(ruleId, FloorLevelForConfidence(LevelWarning, finding.Confidence), viewMessage, finding.SourcePath, finding.Line, finding.Column);
        }

        if (finding.Kind == SargabilityFindingKind.SpatialIndexBypassed)
        {
            var spatialMessage = $"Column '{finding.ColumnName}' of '{finding.TableQualifiedName}' has a spatial index that this predicate cannot use; {finding.Detail} asks the same question and uses it.{DynamicSqlOriginNote(finding.DynamicSqlCallSite)}";
            return BuildResult(ruleId, FloorLevelForConfidence(LevelWarning, finding.Confidence), spatialMessage, finding.SourcePath, finding.Line, finding.Column);
        }

        if (finding.Kind == SargabilityFindingKind.SpatialNearestNeighborNotIndexed)
        {
            var nearestMessage = $"TOP sorts by {finding.Detail} without a WHERE condition on it, so the spatial index on '{finding.TableQualifiedName}' is not used; add {finding.Detail} IS NOT NULL.{DynamicSqlOriginNote(finding.DynamicSqlCallSite)}";
            return BuildResult(ruleId, FloorLevelForConfidence(LevelWarning, finding.Confidence), nearestMessage, finding.SourcePath, finding.Line, finding.Column);
        }

        if (finding.Kind == SargabilityFindingKind.SpatialNearestNeighborTargetNotConstant)
        {
            var targetMessage = $"TOP sorts by {finding.Detail} from a point that is not a variable of the column's type, so the spatial index on '{finding.TableQualifiedName}' is never used; assign the point to such a variable first and add IS NOT NULL.{DynamicSqlOriginNote(finding.DynamicSqlCallSite)}";
            return BuildResult(ruleId, FloorLevelForConfidence(LevelWarning, finding.Confidence), targetMessage, finding.SourcePath, finding.Line, finding.Column);
        }

        if (finding.Kind == SargabilityFindingKind.SelectiveXmlIndexTypeMismatch)
        {
            var xmlMessage = $"value() on '{finding.TableQualifiedName}.{finding.ColumnName}' asks for a type the selective XML index does not serve ({finding.Detail}), so every row's XML is read.{DynamicSqlOriginNote(finding.DynamicSqlCallSite)}";
            return BuildResult(ruleId, FloorLevelForConfidence(LevelWarning, finding.Confidence), xmlMessage, finding.SourcePath, finding.Line, finding.Column);
        }

        if (finding.Kind == SargabilityFindingKind.JsonIndexPathNotCovered)
        {
            var jsonMessage = $"The JSON index on '{finding.TableQualifiedName}.{finding.ColumnName}' does not list the path {finding.Detail}, so every document is read.{DynamicSqlOriginNote(finding.DynamicSqlCallSite)}";
            return BuildResult(ruleId, FloorLevelForConfidence(LevelWarning, finding.Confidence), jsonMessage, finding.SourcePath, finding.Line, finding.Column);
        }

        if (finding.Kind == SargabilityFindingKind.PartitionEliminationLost)
        {
            var partitionCause = PartitionEliminationDetail.IsImplicitConversion(finding.Detail)
                ? $"is converted implicitly by the type of the value it is compared with ({finding.Detail![PartitionEliminationDetail.ImplicitConversionPrefix.Length..]})"
                : $"is wrapped{detail}";
            var partitionMessage = $"Column '{finding.ColumnName}' is the partitioning column of '{finding.TableQualifiedName}' and {partitionCause}, so the plan reads every partition.{DynamicSqlOriginNote(finding.DynamicSqlCallSite)}";
            return BuildResult(ruleId, FloorLevelForConfidence(LevelWarning, finding.Confidence), partitionMessage, finding.SourcePath, finding.Line, finding.Column);
        }

        var isConfirmedIndexed = finding.Indexed == true;
        var level = isConfirmedIndexed ? LevelWarning : LevelNote;
        level = FloorLevelForConfidence(level, finding.Confidence);
        var indexNote = finding.TableQualifiedName is { } table
            ? $" [{table}.{finding.ColumnName}, indexed={IndexedDisplay(finding.Indexed)}]"
            : string.Empty;
        var message = $"Column '{finding.ColumnName}' is used in a non-sargable predicate{detail}.{indexNote}{DynamicSqlOriginNote(finding.DynamicSqlCallSite)}";

        return BuildResult(ruleId, level, message, finding.SourcePath, finding.Line, finding.Column);
    }

    private static SarifResult ToResult(TypedPredicateFinding finding)
    {
        var ruleId = SarifRuleCatalog.RuleId(SarifRuleCatalog.VerdictRuleId(finding.Verdict), finding.Confidence);
        var baseLevel = finding.Verdict switch
        {
            Verdict.ScanForced => LevelError,
            Verdict.RangeSeek => LevelWarning,
            _ => LevelNote,
        };

        var level = finding.Column.Indexed == true ? baseLevel : DowngradeOneLevel(baseLevel);
        level = FloorLevelForConfidence(level, finding.Confidence);

        var depthNote = DescribeDepth(finding.Column.Depth);
        var indexNote = DescribeIndexNote(finding.Column);
        var reasonNote = finding.UnknownReason is { } reason ? $" [{reason}]" : string.Empty;
        var snippetNote = finding.PredicateFragmentText is { } snippet ? $" - `{snippet}`" : string.Empty;
        var message = $"{finding.Verdict}: '{finding.Column.TableQualifiedName}.{finding.Column.ColumnName}'{indexNote}{depthNote}{reasonNote}.{DynamicSqlOriginNote(finding.DynamicSqlCallSite)}{snippetNote}";

        return BuildResult(ruleId, level, message, finding.SourcePath, finding.Line, finding.ColumnPosition);
    }

    private static SarifResult ToResult(ExpressionDerivedFinding finding)
    {
        var chain = string.Join(" <- ", finding.TransformationChain.Select(DescribeTransformationSite));
        var underlying = finding.UnderlyingBaseColumns.Count == 0
            ? "no traceable base column"
            : string.Join(", ", finding.UnderlyingBaseColumns.Select(bc => $"{bc.TableQualifiedName}.{bc.ColumnName}{(bc.Indexed ? " (indexed)" : " (not indexed)")}"));
        var message = $"Column '{finding.ColumnName}' is a computed expression by the time it reaches this predicate ({chain}); underlying: {underlying}.{DynamicSqlOriginNote(finding.DynamicSqlCallSite)}";

        var anyUnderlyingIndexed = finding.UnderlyingBaseColumns.Any(bc => bc.Indexed);
        var level = anyUnderlyingIndexed ? LevelError : DowngradeOneLevel(LevelError);
        level = FloorLevelForConfidence(level, finding.Confidence);
        var ruleId = SarifRuleCatalog.RuleId(SarifRuleCatalog.ExpressionDerivedRuleId, finding.Confidence);

        return BuildResult(ruleId, level, message, finding.SourcePath, finding.Line, finding.ColumnPosition);
    }

    private static SarifResult ToResult(AnsiPaddingOffColumnFinding finding)
    {

        var message = $"'{finding.TableQualifiedName}.{finding.ColumnName}' has ANSI_PADDING OFF in its own catalog state (sys.columns.is_ansi_padded = 0) - every write into it silently strips trailing blanks/zero bytes regardless of the writing session's own ANSI_PADDING setting.";
        var ruleId = SarifRuleCatalog.RuleId(SarifRuleCatalog.ColumnAnsiPaddingOffRuleId, finding.Confidence);
        var level = FloorLevelForConfidence(LevelWarning, finding.Confidence);

        return BuildResult(ruleId, level, message, finding.SourcePath, finding.Line, startColumn: 1);
    }

    private static SarifResult ToResult(ProcCallArgumentMismatchFinding finding)
    {

        var ruleId = SarifRuleCatalog.RuleId(SarifRuleCatalog.ProcCallArgumentMismatchRuleId, finding.Confidence);
        var level = FloorLevelForConfidence(LevelWarning, finding.Confidence);
        var callerLabel = finding.CallerScopeQualifiedName ?? TopLevelBatchCallerLabel;
        var message = finding.IsOutputWriteback
            ? $"EXEC '{finding.CalleeQualifiedName}': OUTPUT parameter '{finding.FormalParameterName}' ({finding.FormalParameterTypeDisplay}) writes its final value back into '{finding.CallerExpressionDisplay}' ({finding.CallerTypeDisplay}) in {callerLabel} - {WriteLossRiskText.Sentence(finding.Kind)}."
            : $"EXEC '{finding.CalleeQualifiedName}': parameter '{finding.FormalParameterName}' ({finding.FormalParameterTypeDisplay}) receives '{finding.CallerExpressionDisplay}' ({finding.CallerTypeDisplay}) from {callerLabel} - {WriteLossRiskText.Sentence(finding.Kind)}.";

        return BuildResult(ruleId, level, message, finding.SourcePath, finding.Line, startColumn: finding.Column);
    }

    private static SarifResult ToResult(TvfCallArgumentMismatchFinding finding)
    {
        var ruleId = SarifRuleCatalog.RuleId(finding.RuleId, finding.Confidence);
        var level = FloorLevelForConfidence(LevelWarning, finding.Confidence);
        var callerLabel = finding.CallerScopeQualifiedName ?? TopLevelBatchCallerLabel;
        var message = $"'{finding.CalleeQualifiedName}': parameter '{finding.FormalParameterName}' ({finding.FormalParameterTypeDisplay}) receives '{finding.CallerExpressionDisplay}' ({finding.CallerTypeDisplay}) from {callerLabel} - {WriteLossRiskText.Sentence(finding.Kind)}.";

        return BuildResult(ruleId, level, message, finding.SourcePath, finding.Line, startColumn: finding.Column);
    }

    private static SarifResult ToResult(ProcCallTableValuedArgumentMismatchFinding finding)
    {

        var ruleId = SarifRuleCatalog.RuleId(SarifRuleCatalog.ProcCallTableValuedArgumentMismatchRuleId, finding.Confidence);
        var level = FloorLevelForConfidence(LevelWarning, finding.Confidence);
        var callerLabel = finding.CallerScopeQualifiedName ?? TopLevelBatchCallerLabel;
        var message = $"EXEC '{finding.CalleeQualifiedName}': table-valued parameter '{finding.FormalParameterName}' ({finding.TableTypeQualifiedName}) column '{finding.ColumnName}' ({finding.ColumnTypeDisplay}) was populated with '{finding.CallerExpressionDisplay}' ({finding.CallerTypeDisplay}) in {callerLabel} - {WriteLossRiskText.Sentence(finding.Kind)}.";

        return BuildResult(ruleId, level, message, finding.SourcePath, finding.Line, startColumn: finding.Column);
    }

    private static SarifResult ToResult(SpExecuteSqlParameterMismatchFinding finding)
    {

        var ruleId = SarifRuleCatalog.RuleId(SarifRuleCatalog.SpExecuteSqlParameterMismatchRuleId, finding.Confidence);
        var level = FloorLevelForConfidence(LevelWarning, finding.Confidence);
        var callerLabel = finding.CallerScopeQualifiedName ?? TopLevelBatchCallerLabel;
        var message = finding.IsOutputWriteback
            ? $"sp_executesql: declared OUTPUT parameter '{finding.ParameterName}' ({finding.DeclaredParameterTypeDisplay}) writes its final value back into '{finding.CallerExpressionDisplay}' ({finding.CallerTypeDisplay}) in {callerLabel} - {WriteLossRiskText.Sentence(finding.Kind)}."
            : $"sp_executesql: declared parameter '{finding.ParameterName}' ({finding.DeclaredParameterTypeDisplay}) receives '{finding.CallerExpressionDisplay}' ({finding.CallerTypeDisplay}) from {callerLabel} - {WriteLossRiskText.Sentence(finding.Kind)}.";

        return BuildResult(ruleId, level, message, finding.SourcePath, finding.Line, startColumn: finding.Column);
    }

    private static SarifResult ToResult(TemporalBoundaryPrecisionFinding finding)
    {

        var ruleId = SarifRuleCatalog.RuleId(SarifRuleCatalog.TemporalBoundaryPrecisionRuleId, finding.Confidence);
        var level = FloorLevelForConfidence(LevelError, finding.Confidence);
        var message = $"'{finding.TableQualifiedName}.{finding.ColumnName}' (scale {finding.ColumnScale}) is limited by upper bound '{finding.BoundaryLiteralText}' ({(finding.BoundaryIsDateOnly ? "a date with no time of day" : $"{finding.BoundaryLiteralFractionalDigits} fractional digit(s)")}) - later values of the last period are silently excluded. Rewrite as >= start AND < (start of the next period).";

        return BuildResult(ruleId, level, message, finding.SourcePath, finding.Line, startColumn: finding.Column);
    }

    private static SarifResult ToResult(MaxTypedColumnFinding finding)
    {

        var ruleId = SarifRuleCatalog.RuleId(SarifRuleCatalog.MaxTypedColumnRuleId(finding.Kind), finding.Confidence);
        var level = FloorLevelForConfidence(LevelNote, finding.Confidence);
        var message =
            $"'{finding.TableQualifiedName}.{finding.ColumnName}' is declared {finding.TypeDisplay} - MAX-typed columns can never be an index key column, so no predicate/join on it can ever seek.";

        return BuildResult(ruleId, level, message, finding.SourcePath, finding.Line, startColumn: 1);
    }

    private static SarifResult ToResult(MemoryOptimizedSchemaOnlyDurabilityFinding finding)
    {
        var ruleId = SarifRuleCatalog.RuleId(SarifRuleCatalog.MemoryOptimizedSchemaOnlyDurabilityRuleId, finding.Confidence);
        var level = FloorLevelForConfidence(LevelError, finding.Confidence);
        var message = $"Memory-optimized table '{finding.TableQualifiedName}' is declared WITH (DURABILITY = SCHEMA_ONLY) - only its schema is persisted, so every row is lost on a server restart, failover, or database restore/attach, with no error or warning.";

        return BuildResult(ruleId, level, message, finding.SourcePath, finding.Line, startColumn: 1);
    }

    private static SarifResult ToResult(PartialCompositeForeignKeyJoinFinding finding)
    {

        var ruleId = SarifRuleCatalog.RuleId(SarifRuleCatalog.PartialCompositeForeignKeyJoinRuleId, finding.Confidence);
        var level = FloorLevelForConfidence(LevelWarning, finding.Confidence);
        var matched = string.Join(", ", finding.MatchedColumnPairs.Select(p => $"{p.ParentColumnName}={p.ReferencedColumnName}"));
        var missing = string.Join(", ", finding.MissingColumnPairs.Select(p => $"{p.ParentColumnName}={p.ReferencedColumnName}"));
        var message = $"FK '{finding.ConstraintName}': join between '{finding.ParentTableQualifiedName}' and '{finding.ReferencedTableQualifiedName}' matches [{matched}] but omits [{missing}] - a parent row can match more than one child row than the declared relationship allows.";

        return BuildResult(ruleId, level, message, finding.SourcePath, finding.Line, startColumn: finding.Column);
    }

    private static SarifResult ToResult(OuterJoinPredicateCollapseFinding finding)
    {

        var ruleId = SarifRuleCatalog.RuleId(SarifRuleCatalog.OuterJoinPredicateCollapseRuleId, finding.Confidence);
        var level = FloorLevelForConfidence(LevelWarning, finding.Confidence);
        var kindText = finding.Kind switch
        {
            OuterJoinPredicateCollapseKind.LeftOuterJoin => "LEFT OUTER JOIN",
            OuterJoinPredicateCollapseKind.RightOuterJoin => "RIGHT OUTER JOIN",
            _ => "FULL OUTER JOIN",
        };
        var message = $"WHERE compares '{finding.NullSupplyingTableQualifiedName}.{finding.ColumnName}', the null-supplying side of a {kindText}, with no OR ... IS NULL guard - unmatched rows are discarded, silently turning the {kindText} into an INNER JOIN.";

        return BuildResult(ruleId, level, message, finding.SourcePath, finding.Line, startColumn: finding.Column);
    }

    private static SarifResult ToResult(OrAcrossColumnsFinding finding)
    {
        var ruleId = SarifRuleCatalog.RuleId(SarifRuleCatalog.OrAcrossColumnsWithOuterReferenceRuleId, finding.Confidence);
        var level = FloorLevelForConfidence(LevelWarning, finding.Confidence);
        var columns = string.Join(", ", finding.ArmColumns);
        var message =
            $"This OR compares different columns ({columns}) of {finding.TableQualifiedName} ({finding.TableAlias}) with another table in this {finding.Form.Label()}. Each column leads an index, but with the OR reading another table the engine does not seek per column: it scans {finding.TableQualifiedName} under a Table Spool and re-tests the OR for every outer row. One join or EXISTS per column combined with UNION, or a FORCESEEK hint, seeks each index.";

        return BuildResult(ruleId, level, message, finding.SourcePath, finding.Line, startColumn: finding.Column);
    }

    private static SarifResult ToResult(WindowPartitionVariableFinding finding)
    {
        var ruleId = SarifRuleCatalog.RuleId(SarifRuleCatalog.WindowPartitionVariableBelowCompat160RuleId, finding.Confidence);
        var level = FloorLevelForConfidence(LevelWarning, finding.Confidence);
        var message =
            $"The filter on {finding.PartitionColumn} compares it with {finding.VariableName}, but {finding.TableQualifiedName} is read through a window function partitioned by that column at compatibility level {finding.CompatibilityLevel}. Below level 160 the optimizer does not push a variable or parameter filter below the window function, so it reads the table without a seek on [{finding.IndexName}] and filters afterwards. A literal value, OPTION (RECOMPILE), or compatibility level 160 or higher lets the filter reach the index.";

        return BuildResult(ruleId, level, message, finding.SourcePath, finding.Line, startColumn: finding.Column);
    }

    private static SarifResult ToResult(SetOptionFinding finding)
    {

        var ruleId = SarifRuleCatalog.RuleId(SarifRuleCatalog.SetOptionRuleId(finding.Kind), finding.Confidence);
        var level = FloorLevelForConfidence(LevelError, finding.Confidence);
        var touchedDisplay = DescribeTouchedObjectForSetOption(finding);
        var message = finding.Kind switch
        {
            SetOptionFindingKind.QuotedIdentifierOffBlocksIndexedFeature =>
                $"'{finding.ModuleQualifiedName}' was compiled under QUOTED_IDENTIFIER OFF{touchedDisplay}.",
            SetOptionFindingKind.AnsiNullsOffBlocksIndexedFeature =>
                $"'{finding.ModuleQualifiedName}' was compiled under ANSI_NULLS OFF{touchedDisplay}.",
            SetOptionFindingKind.NumericRoundabortOnBlocksIndexedFeature =>
                $"'{finding.ModuleQualifiedName}': SET NUMERIC_ROUNDABORT ON{touchedDisplay}.",
            SetOptionFindingKind.AnsiWarningsOffBlocksIndexedFeature =>
                $"'{finding.ModuleQualifiedName}': SET ANSI_WARNINGS OFF{touchedDisplay}.",
            SetOptionFindingKind.AnsiPaddingOffBlocksIndexedFeature =>
                $"'{finding.ModuleQualifiedName}': SET ANSI_PADDING OFF{touchedDisplay}.",
            _ => $"'{finding.ModuleQualifiedName}': SET CONCAT_NULL_YIELDS_NULL OFF{touchedDisplay}.",
        };

        return BuildResult(ruleId, level, message, finding.SourcePath, finding.Line, startColumn: finding.Column);
    }

    private static SarifResult ToResult(CheckConstraintPredicateContradictionFinding finding)
    {
        var ruleId = SarifRuleCatalog.RuleId(SarifRuleCatalog.CheckConstraintPredicateContradictionRuleId(finding.Kind), finding.Confidence);
        var level = FloorLevelForConfidence(LevelError, finding.Confidence);
        var message = finding.Kind == CheckConstraintPredicateContradictionKind.CheckConstraintInterval
            ? $"'{finding.TableQualifiedName}.{finding.ColumnName}' is compared against a literal that falls entirely outside trusted CHECK constraint '{finding.ConstraintName}''s own interval - the optimizer proves this branch unsatisfiable at compile time and folds it to a Constant Scan."
            : $"'{finding.TableQualifiedName}.{finding.ColumnName}' is tested IS NULL, but the catalog declares this column NOT NULL - the optimizer proves this branch unsatisfiable at compile time and folds it to a Constant Scan.";

        return BuildResult(ruleId, level, message, finding.SourcePath, finding.Line, startColumn: finding.Column);
    }

    private static SarifResult ToResult(UnderLengthParameterFinding finding)
    {

        var ruleId = SarifRuleCatalog.RuleId(SarifRuleCatalog.UnderLengthParameterRuleId, finding.Confidence);
        var level = FloorLevelForConfidence(LevelWarning, finding.Confidence);
        var otherLengthDisplay = finding.IsImplicitDefault ? "no explicit length (defaults to 1)" : $"length {finding.OtherOperandLength}";
        var shapeNote = finding.ChangesRangeOrPatternShape
            ? $" - truncation changes what the '{finding.Operator}' comparison itself means (a shorter pattern/bound), not just which exact value it excludes"
            : " - the compared value is silently truncated before the predicate ever runs, which can exclude rows that should match or match rows that shouldn't";
        var message = $"'{finding.TableQualifiedName}.{finding.ColumnName}' (length {finding.ColumnLength}) is compared against a parameter/variable/expression declared with {otherLengthDisplay}{shapeNote}.";

        return BuildResult(ruleId, level, message, finding.SourcePath, finding.Line, startColumn: finding.Column);
    }

    private static SarifResult ToResult(AnsiPaddingMismatchFinding finding)
    {

        var ruleId = SarifRuleCatalog.RuleId(SarifRuleCatalog.AnsiPaddingMismatchRuleId, finding.Confidence);
        var level = FloorLevelForConfidence(LevelError, finding.Confidence);
        var message = $"'{finding.TableQualifiedName}.{finding.ColumnName}' is a non-ANSI-padded column (trailing blanks stripped at INSERT) compared via LIKE against pattern {finding.PatternLiteralText}, whose trailing whitespace is significant - this predicate can never match any value the column could ever store.";

        return BuildResult(ruleId, level, message, finding.SourcePath, finding.Line, startColumn: finding.Column);
    }

    private static SarifResult ToResult(CatchAllPredicateFinding finding)
    {

        var ruleId = SarifRuleCatalog.RuleId(SarifRuleCatalog.CatchAllPredicateRuleId, finding.Confidence);
        var level = FloorLevelForConfidence(finding.Indexed ? LevelWarning : LevelNote, finding.Confidence);
        var indexedNote = finding.Indexed ? string.Empty : " (would defeat an index if one existed - none is confirmed indexed today)";
        var message = $"'{finding.TableQualifiedName}.{finding.ColumnName}' = {finding.ParameterName} OR {finding.ParameterName} IS NULL{indexedNote} - one cached plan must stay correct for every NULL/non-NULL state of this parameter, typically forcing a scan.";

        return BuildResult(ruleId, level, message, finding.SourcePath, finding.Line, startColumn: finding.Column);
    }

    private static SarifResult ToResult(LocalVariablePredicateFinding finding)
    {

        var ruleId = SarifRuleCatalog.RuleId(SarifRuleCatalog.LocalVariablePredicateRuleId, finding.Confidence);
        var level = FloorLevelForConfidence(LevelNote, finding.Confidence);
        var message = $"'{finding.TableQualifiedName}.{finding.ColumnName}' {finding.Operator} {finding.VariableName} - a DECLARE'd local, not a formal parameter, so its value is invisible to the cardinality estimator (it uses a value-independent estimate). The predicate still seeks if the column is indexed; only the row-count estimate is at risk.";

        return BuildResult(ruleId, level, message, finding.SourcePath, finding.Line, startColumn: finding.Column);
    }

    private static SarifResult ToResult(FilteredIndexParameterMismatchFinding finding)
    {

        var ruleId = SarifRuleCatalog.RuleId(SarifRuleCatalog.FilteredIndexParameterMismatchRuleId, finding.Confidence);
        var level = FloorLevelForConfidence(LevelError, finding.Confidence);
        var operandKind = finding.IsFormalParameter ? "formal parameter" : "local variable";
        var message = $"'{finding.TableQualifiedName}.{finding.ColumnName}' {finding.Operator} {finding.VariableName} - filtered index '{finding.IndexName ?? "<unnamed>"}' has the filter {finding.FilterDefinition}, and the optimizer only matches a filtered index when the query's own conditions imply that filter. A {operandKind} gives the optimizer no value for this column, only that it is not null, so the index is not used and the plan carries an unmatched-indexes warning, whatever value {finding.VariableName} holds at runtime. OPTION (RECOMPILE) lets the statement embed the value and match the index.";

        return BuildResult(ruleId, level, message, finding.SourcePath, finding.Line, startColumn: finding.Column);
    }

    private static SarifResult ToResult(ParameterReassignmentPredicateFinding finding)
    {

        var ruleId = SarifRuleCatalog.RuleId(SarifRuleCatalog.ParameterReassignmentPredicateRuleId, finding.Confidence);
        var level = FloorLevelForConfidence(LevelNote, finding.Confidence);
        var message = $"'{finding.TableQualifiedName}.{finding.ColumnName}' {finding.Operator} @{finding.ParameterName} - {finding.ParameterName} is a formal parameter reassigned at line {finding.ReassignmentLine} before this predicate runs, so an estimate compiled with the procedure is built from the caller's original argument, not the value this comparison uses. The predicate still seeks if the column is indexed; only the row-count estimate is at risk.";

        return BuildResult(ruleId, level, message, finding.SourcePath, finding.Line, startColumn: finding.Column);
    }

    private static SarifResult ToResult(ForcedParameterizationFinding finding)
    {

        var ruleId = SarifRuleCatalog.RuleId(SarifRuleCatalog.ForcedParameterizationRuleId(finding.Kind), finding.Confidence);
        var level = FloorLevelForConfidence(LevelWarning, finding.Confidence);
        return BuildResult(ruleId, level, finding.DetailText, finding.SourcePath, finding.Line, startColumn: finding.Column);
    }

    private static SarifResult ToResult(DeprecatedSyntaxFinding finding)
    {

        var ruleId = SarifRuleCatalog.RuleId(SarifRuleCatalog.DeprecatedSyntaxRuleId(finding.Kind), finding.Confidence);
        var level = FloorLevelForConfidence(LevelWarning, finding.Confidence);

        return BuildResult(ruleId, level, finding.DetailText, finding.SourcePath, finding.Line, startColumn: finding.Column);
    }

    private static SarifResult ToResult(ControlFlowRiskFinding finding)
    {

        var ruleId = SarifRuleCatalog.RuleId(SarifRuleCatalog.ControlFlowRiskRuleId(finding.Kind), finding.Confidence);
        var baseLevel = finding.Kind is ControlFlowRiskFindingKind.CaseExpressionMissingElse
            or ControlFlowRiskFindingKind.NonDeterministicCaseInput
            or ControlFlowRiskFindingKind.SubqueryColumnBindsToOuterQuery
            or ControlFlowRiskFindingKind.InsertTopIgnoresOrderBy
            or ControlFlowRiskFindingKind.ProcedureReturnCoerced
            or ControlFlowRiskFindingKind.SetRowCountWithoutOrderBy
            or ControlFlowRiskFindingKind.CursorLoopReadsAnotherFetchStatus
            or ControlFlowRiskFindingKind.BulkInsertSkipsConstraints
            or ControlFlowRiskFindingKind.LagLeadDefaultConverted
            or ControlFlowRiskFindingKind.DateTimeFloorByIntegerCast
            or ControlFlowRiskFindingKind.ChooseNondeterministicIndex
            or ControlFlowRiskFindingKind.DynamicSetHasNoEffect
            or ControlFlowRiskFindingKind.IntegerRadiansDegrees
            or ControlFlowRiskFindingKind.CaseChangeUtf8ExpansionEmpties
            or ControlFlowRiskFindingKind.UnsizedCastCutsText
            or ControlFlowRiskFindingKind.UnsizedDecimalDropsFraction
            or ControlFlowRiskFindingKind.UnpivotDropsNullRows
            or ControlFlowRiskFindingKind.SetTextSizeSilentCap
            or ControlFlowRiskFindingKind.VectorPropertyUnknownName
            or ControlFlowRiskFindingKind.DateNameLanguageDependent
            or ControlFlowRiskFindingKind.SetForcePlanFreezesJoinOrder
            or ControlFlowRiskFindingKind.NonDeterministicOperandCopied
            or ControlFlowRiskFindingKind.BranchTypeMergeLoss
            or ControlFlowRiskFindingKind.AggregateDecimalScaleCut
            or ControlFlowRiskFindingKind.OrderByNameBindsToConvertedAlias
            or ControlFlowRiskFindingKind.SubqueryColumnComparedWithItself
            or ControlFlowRiskFindingKind.IntegerAverageConvertedToFraction
            or ControlFlowRiskFindingKind.IntegerDivisionConvertedToFraction
            or ControlFlowRiskFindingKind.IntegerQuotientRounded
            or ControlFlowRiskFindingKind.BulkInsertSkipsTriggers
            or ControlFlowRiskFindingKind.IsNumericAcceptsNonNumbers
            or ControlFlowRiskFindingKind.ColonFractionReadAsMilliseconds
            or ControlFlowRiskFindingKind.ToDateTimeOffsetRelabels
            or ControlFlowRiskFindingKind.EmptyStringComparedAsZero
            or ControlFlowRiskFindingKind.HashOfNarrowAndUnicodeTextCompared
            or ControlFlowRiskFindingKind.RandSameForEveryRow
            or ControlFlowRiskFindingKind.TrailingSpaceSeparatorCutByLen
            or ControlFlowRiskFindingKind.IntegerQuotientComparedWithFraction
            or ControlFlowRiskFindingKind.FormatReturnsNull
            or ControlFlowRiskFindingKind.HexTextTruncated
            or ControlFlowRiskFindingKind.OpaqueBytesCastToText
            or ControlFlowRiskFindingKind.ScopeIdentityAfterInsertWithoutIdentity
            or ControlFlowRiskFindingKind.MoneyMultiplicationRounded
            or ControlFlowRiskFindingKind.StringBuiltinNullForLiteral
            or ControlFlowRiskFindingKind.RandSequentialSeed
            or ControlFlowRiskFindingKind.HashBytesUnknownAlgorithm
            or ControlFlowRiskFindingKind.ParseShiftsOffsetToHostTime
            or ControlFlowRiskFindingKind.DateBucketOffsetBucketsInUtc
            or ControlFlowRiskFindingKind.GenerateSeriesAlwaysEmpty
            or ControlFlowRiskFindingKind.TryParseDecimalOverPrecision
            or ControlFlowRiskFindingKind.ChangeTrackingMaskWithoutColumnTracking
            or ControlFlowRiskFindingKind.CollateChangesCodePage
            or ControlFlowRiskFindingKind.BackslashNewlineRemoved
            or ControlFlowRiskFindingKind.LikeNeverMatchesNumericText
            or ControlFlowRiskFindingKind.FormatPrecisionTakenAsCustom
            or ControlFlowRiskFindingKind.FuzzyMatchIgnoresCaseInsensitivity
            or ControlFlowRiskFindingKind.FormatMessageSpecifierTypeMismatch
            or ControlFlowRiskFindingKind.Utf8ColumnComparedWithCodePageLiteral
            or ControlFlowRiskFindingKind.TertiaryWeightsAlwaysNull
            or ControlFlowRiskFindingKind.RepeatedNextValueInOneRow
            or ControlFlowRiskFindingKind.DistinctAggregatesReadInputTwice
            or ControlFlowRiskFindingKind.RepeatedScalarSubquery
            or ControlFlowRiskFindingKind.FormatMessageSystemNumberIsNull
            or ControlFlowRiskFindingKind.GeographyBufferIgnored
            or ControlFlowRiskFindingKind.FractionTruncatedByIntegerArgument
            or ControlFlowRiskFindingKind.GenerateSeriesEstimatesFiftyRows
            or ControlFlowRiskFindingKind.AggregateNotPushedIntoColumnstoreScan
            or ControlFlowRiskFindingKind.FormatMessageCutsLongFormat
            or ControlFlowRiskFindingKind.UnistrOutOfRangeCodePoint            ? LevelError
            : LevelWarning;
        var level = FloorLevelForConfidence(baseLevel, finding.Confidence);

        return BuildResult(ruleId, level, finding.DetailText, finding.SourcePath, finding.Line, startColumn: finding.Column);
    }

    private static SarifResult ToResult(NotInNullableSubqueryFinding finding)
    {

        var ruleId = SarifRuleCatalog.RuleId(SarifRuleCatalog.NotInNullableSubqueryRuleId, finding.Confidence);
        var level = FloorLevelForConfidence(LevelError, finding.Confidence);
        var outerColumnDisplay = finding.OuterColumnName ?? "<expression>";
        var message = $"{outerColumnDisplay} NOT IN (SELECT '{finding.SubqueryTableQualifiedName}.{finding.SubqueryColumnName}' ...) - the subquery column is nullable and unfiltered, {NotInConsequence(finding.UnderDisjunction)} the instant the data contains one NULL there, instead of the expected anti-join result.";

        return BuildResult(ruleId, level, message, finding.SourcePath, finding.Line, startColumn: finding.Column);
    }

    private static SarifResult ToResult(NonUniqueUpdateSourceFinding finding)
    {

        var ruleId = SarifRuleCatalog.RuleId(SarifRuleCatalog.NonUniqueUpdateSourceRuleId, finding.Confidence);
        var level = FloorLevelForConfidence(LevelError, finding.Confidence);
        var joinColumns = string.Join(", ", finding.JoinColumnNames);
        var setColumns = string.Join(", ", finding.SetColumnNames);
        var message = $"UPDATE '{finding.TargetTableQualifiedName}' sets [{setColumns}] from '{finding.SourceTableQualifiedName}' joined on [{joinColumns}], which carries no unique index/constraint covering those columns - if a target row ever matches more than one source row, SQL Server silently picks a value from an unspecified one of them.";

        return BuildResult(ruleId, level, message, finding.SourcePath, finding.Line, startColumn: finding.Column);
    }

    private static SarifResult ToResult(ForcedSerialFinding finding)
    {

        var ruleId = SarifRuleCatalog.RuleId(SarifRuleCatalog.ForcedSerialRuleId(finding.Kind), finding.Confidence);
        var level = FloorLevelForConfidence(LevelWarning, finding.Confidence);
        var message = finding.Kind switch
        {
            ForcedSerialFindingKind.TableVariableModification =>
                $"'{finding.ModuleQualifiedName}' writes to table variable '{finding.DetailText}' - this statement's own plan is forced serial (effective MAXDOP 1).",
            ForcedSerialFindingKind.OutputReturnedToClient =>
                $"'{finding.ModuleQualifiedName}': an OUTPUT clause without INTO returns rows to the client - this statement's own plan is forced serial (effective MAXDOP 1).",
            ForcedSerialFindingKind.UpdatingWritebackVariable =>
                $"'{finding.ModuleQualifiedName}': this SELECT assigns '{finding.DetailText}' from an expression that reads '{finding.ReadVariable ?? finding.DetailText}', a variable the same SELECT assigns - the statement's plan is forced serial (UpdatingWritebackVariable).",
            ForcedSerialFindingKind.IdentityIntoSerialInsert =>
                $"'{finding.ModuleQualifiedName}': this SELECT ... INTO computes IDENTITY() - the identity compute and the table insert run in a serial zone above the parallel part of the plan, where the same SELECT INTO without IDENTITY() inserts in parallel.",
            ForcedSerialFindingKind.InsertBelowParallelInsertLevel =>
                $"'{finding.ModuleQualifiedName}': this INSERT ... SELECT with TABLOCK into a heap runs its insert in a serial zone at a compatibility level below 130, where level 130 or higher can insert in parallel.",
            ForcedSerialFindingKind.JsonIndexUpdate =>
                $"'{finding.ModuleQualifiedName}': this UPDATE writes a column that has a JSON index ({finding.DetailText}) - the statement's plan is forced serial (NoParallelForJsonIndexUpdate).",
            ForcedSerialFindingKind.SelfReferencingLobModification =>
                $"The statement reads {finding.DetailText} while removing or rewriting its large object data, so it can only run serial.",
            ForcedSerialFindingKind.MemoryOptimizedModification =>
                $"Modifying the memory-optimized table {finding.DetailText} keeps the whole statement serial, including the reads that feed it.",
            ForcedSerialFindingKind.TooManyColumnsForExchange =>
                $"{finding.DetailText} columns would have to cross a parallel exchange, so the query can only run serial.",
            ForcedSerialFindingKind.RowCountLimitForcesSerialInsert =>
                $"SET ROWCOUNT is in force, so this insert into {finding.DetailText} runs serial.",
            ForcedSerialFindingKind.ClrTableFunctionDataAccess =>
                $"'{finding.ModuleQualifiedName}': the CLR table-valued function {finding.DetailText} is declared to read data, so this statement can only run serial.",
            ForcedSerialFindingKind.MemoryOptimizedReadBelowParallelLevel =>
                $"'{finding.ModuleQualifiedName}': this statement reads the memory-optimized table {finding.DetailText} at a compatibility level below 130, so it can only run serial.",
            ForcedSerialFindingKind.TablockInsertBlocked =>
                $"'{finding.ModuleQualifiedName}': this INSERT ... SELECT with TABLOCK into a table without a rowstore clustered index stays in a serial zone because '{finding.DetailText}' has a nonclustered index or an enabled trigger, or is also read by the SELECT or is a ledger table.",
            ForcedSerialFindingKind.DynamicCursor =>
                $"'{finding.ModuleQualifiedName}': cursor '{finding.DetailText}' is DYNAMIC - its own defining query plan is forced serial.",
            ForcedSerialFindingKind.FastForwardCursor =>
                $"'{finding.ModuleQualifiedName}': cursor '{finding.DetailText}' is FAST_FORWARD (or the equivalent bare FORWARD_ONLY READ_ONLY) - its own defining query plan is forced serial.",
            _ => $"'{finding.ModuleQualifiedName}': {finding.DetailText}{(finding.DetailText!.StartsWith("@@", StringComparison.Ordinal) ? string.Empty : "()")} referenced inside a query with a FROM clause forces that query's plan serial.",
        };

        return BuildResult(ruleId, level, message, finding.SourcePath, finding.Line, startColumn: finding.Column);
    }

    private static SarifResult ToResult(SelfReferencingDmlFinding finding)
    {

        var ruleId = SarifRuleCatalog.RuleId(SarifRuleCatalog.SelfReferencingDmlRuleId, finding.Confidence);
        var level = FloorLevelForConfidence(LevelWarning, finding.Confidence);
        var viaDisplay = finding.Kind == SelfReferencingDmlFindingKind.ThroughView
            ? $" (through view '{finding.ReadSideQualifiedName}')"
            : string.Empty;
        var message = $"{finding.StatementKind} on '{finding.TargetTableQualifiedName}' also reads from that same table{viaDisplay} - the engine must isolate the read side from the write side, which typically costs an extra Eager Spool or Sort unless the chosen plan already reads the table through a blocking operator.";

        return BuildResult(ruleId, level, message, finding.SourcePath, finding.Line, startColumn: finding.Column);
    }

    private static SarifResult ToResult(UntrustedConstraintFinding finding)
    {

        var ruleId = SarifRuleCatalog.RuleId(SarifRuleCatalog.UntrustedConstraintRuleId(finding.Kind), finding.Confidence);
        var level = FloorLevelForConfidence(LevelWarning, finding.Confidence);
        var message = finding.Kind == UntrustedConstraintFindingKind.ForeignKey
            ? $"'{finding.ConstraintName}' (FOREIGN KEY on '{finding.TableQualifiedName}' referencing '{finding.ReferencedTableQualifiedName}') is untrusted - the engine does not guarantee every row has a parent, so a join to the parent that reads none of its columns is kept in the plan instead of being eliminated, and other key-based rewrites are unavailable."
            : $"'{finding.ConstraintName}' (CHECK constraint on '{finding.TableQualifiedName}') is untrusted - the engine does not guarantee it holds over existing rows, so constraint-based query rewrites that assume its predicate are unavailable."
            + NotForReplicationNote(finding.NotForReplication);

        return BuildResult(ruleId, level, message, finding.SourcePath, finding.Line, startColumn: null);
    }

    private static SarifResult ToResult(CheckConstraintFinding finding)
    {

        var ruleId = SarifRuleCatalog.RuleId(SarifRuleCatalog.CheckConstraintRuleId(finding.Kind), finding.Confidence);
        var level = FloorLevelForConfidence(LevelError, finding.Confidence);
        var message = finding.Kind switch
        {
            CheckConstraintFindingKind.NullNotHandled =>
                $"'{finding.ConstraintName}' (CHECK on '{finding.TableQualifiedName}.{finding.ColumnName}') has no IS NULL/IS NOT NULL test against '{finding.ColumnName}' anywhere in its predicate, and '{finding.ColumnName}' is nullable - a NULL value silently passes this constraint under SQL Server's three-valued logic, even though the constraint reads as if it forbids bad data.",
            _ => throw new ArgumentOutOfRangeException(nameof(finding), finding.Kind, "Unhandled CheckConstraintFindingKind."),
        };

        return BuildResult(ruleId, level, message, finding.SourcePath, finding.Line, startColumn: null);
    }

    private static SarifResult ToResult(StaleSelectStarViewFinding finding)
    {
        var ruleId = SarifRuleCatalog.RuleId(SarifRuleCatalog.StaleSelectStarViewRuleId, finding.Confidence);
        var level = FloorLevelForConfidence(LevelWarning, finding.Confidence);
        var viewColumns = string.Join(", ", finding.ViewCompiledColumns);
        var tableColumns = string.Join(", ", finding.BaseTableCurrentColumns);
        var message = $"'{finding.ViewQualifiedName}' (SELECT * FROM '{finding.BaseTableQualifiedName}') has a compiled column list [{viewColumns}] that no longer matches '{finding.BaseTableQualifiedName}''s current columns [{tableColumns}] - a later ALTER TABLE ADD/DROP COLUMN never propagated to this view; if a drop and a later add shifted column identity, this view may be silently surfacing real data under a stale, wrong column label, not merely missing/adding a column.";

        return BuildResult(ruleId, level, message, finding.SourcePath, finding.Line, startColumn: null);
    }

    private static SarifResult ToResult(BareTopNoOrderByFinding finding)
    {

        var ruleId = SarifRuleCatalog.RuleId(SarifRuleCatalog.BareTopNoOrderByRuleId, finding.Confidence);
        var level = FloorLevelForConfidence(LevelWarning, finding.Confidence);
        var message = "TOP with no ORDER BY anywhere in this query - SQL Server does not guarantee which rows TOP returns, or their order, without an ORDER BY; the returned row set can change run to run with plan choice, parallelism, or statistics drift.";

        return BuildResult(ruleId, level, message, finding.SourcePath, finding.Line, finding.Column);
    }

    private static SarifResult ToResult(VariableAccumulationOrderByExpressionFinding finding)
    {
        var ruleId = SarifRuleCatalog.RuleId(SarifRuleCatalog.VariableAccumulationOrderByExpressionRuleId, finding.Confidence);
        var level = FloorLevelForConfidence(LevelWarning, finding.Confidence);
        var message = $"This SELECT accumulates into '{finding.Variable}' while ordering by '{finding.OrderByText}' on '{finding.TableQualifiedName}' - the engine cannot push a sort on this expression below the assignment, so the assignment is evaluated before the Sort, every row sees the variable's starting value, and only the last sorted row's contribution survives (order the rows by a plain column, or build the value with STRING_AGG or a set-based aggregate).";

        return BuildResult(ruleId, level, message, finding.SourcePath, finding.Line, finding.Column);
    }

    private static SarifResult ToResult(OrderByCollationTertiaryKeyFinding finding)
    {
        var ruleId = SarifRuleCatalog.RuleId(SarifRuleCatalog.OrderByCollationTertiaryKeyRuleId, finding.Confidence);
        var level = FloorLevelForConfidence(LevelWarning, finding.Confidence);
        var message = $"ORDER BY '{finding.ColumnName}' on '{finding.TableQualifiedName}' under the SQL collation '{finding.CollationName}' - SQL Server adds a hidden tertiary_weights({finding.ColumnName}) sort key, so index '{finding.IndexName}' cannot deliver the order and the plan needs a Sort (a TopN Sort under TOP) where a non-flagged collation would read the index in order.";

        return BuildResult(ruleId, level, message, finding.SourcePath, finding.Line, finding.Column);
    }

    private static SarifResult ToResult(StringAggMissingOrderFinding finding)
    {
        var ruleId = SarifRuleCatalog.RuleId(SarifRuleCatalog.StringAggMissingOrderRuleId, finding.Confidence);
        var level = FloorLevelForConfidence(LevelWarning, finding.Confidence);
        var message = "STRING_AGG with no WITHIN GROUP (ORDER BY ...) - SQL Server does not guarantee the concatenation order; it always follows whatever order the plan's Stream Aggregate consumes rows in, which changes silently with the chosen plan (e.g. an added or dropped index).";

        return BuildResult(ruleId, level, message, finding.SourcePath, finding.Line, finding.Column);
    }

    private static SarifResult ToResult(ForXmlPathMissingOrderFinding finding)
    {
        var ruleId = SarifRuleCatalog.RuleId(SarifRuleCatalog.ForXmlPathMissingOrderRuleId, finding.Confidence);
        var level = FloorLevelForConfidence(LevelWarning, finding.Confidence);
        var message = "SELECT ... FOR XML PATH with no ORDER BY - the row order feeding this classic string-concatenation idiom is not guaranteed and changes silently with the chosen plan (e.g. an added or dropped index), the same missing-order gap STRING_AGG has.";

        return BuildResult(ruleId, level, message, finding.SourcePath, finding.Line, finding.Column);
    }

    private static SarifResult ToResult(ForXmlAutoMissingOrderFinding finding)
    {
        var ruleId = SarifRuleCatalog.RuleId(SarifRuleCatalog.ForXmlAutoMissingOrderRuleId, finding.Confidence);
        var level = FloorLevelForConfidence(LevelWarning, finding.Confidence);
        const string message = "SELECT ... FOR XML AUTO with no ORDER BY - element order and parent-child nesting depend on the plan's row order.";

        return BuildResult(ruleId, level, message, finding.SourcePath, finding.Line, finding.Column);
    }

    private static SarifResult ToResult(ModuleIgnoredSetOptionFinding finding)
    {
        var ruleId = SarifRuleCatalog.RuleId(SarifRuleCatalog.ModuleIgnoredSetOptionRuleId, finding.Confidence);
        var level = FloorLevelForConfidence(LevelWarning, finding.Confidence);
        var message = $"SET {finding.OptionName} {finding.RequestedSetting} inside '{finding.ModuleName}' is silently ignored by SQL Server; the module uses its CREATE-time setting.";

        return BuildResult(ruleId, level, message, finding.SourcePath, finding.Line, finding.Column);
    }

    private static SarifResult ToResult(JsonArrayAggMissingOrderFinding finding)
    {
        var ruleId = SarifRuleCatalog.RuleId(SarifRuleCatalog.JsonArrayAggMissingOrderRuleId, finding.Confidence);
        var level = FloorLevelForConfidence(LevelWarning, finding.Confidence);
        var message = "JSON_ARRAYAGG with no ORDER BY - the array element order is not guaranteed and changes silently with the chosen plan (e.g. an added or dropped index); JSON_ARRAYAGG orders its own way, via an ORDER BY inside the call's argument list, not WITHIN GROUP.";

        return BuildResult(ruleId, level, message, finding.SourcePath, finding.Line, finding.Column);
    }

    private static SarifResult ToResult(JsonObjectDuplicateKeyFinding finding)
    {
        var ruleId = SarifRuleCatalog.RuleId(SarifRuleCatalog.JsonObjectDuplicateKeyRuleId, finding.Confidence);
        var level = FloorLevelForConfidence(LevelWarning, finding.Confidence);
        var message = $"JSON_OBJECT call repeats the literal key '{finding.DuplicateKey}' - the engine accepts this with no error and emits both keys (with RETURNING json only the first is kept); JSON_VALUE and similar readers silently resolve to the first occurrence, discarding every later value written under the same key.";

        return BuildResult(ruleId, level, message, finding.SourcePath, finding.Line, finding.Column);
    }

    private static SarifResult ToResult(JsonPathCaseCollisionFinding finding)
    {
        var ruleId = SarifRuleCatalog.RuleId(SarifRuleCatalog.JsonPathCaseCollisionRuleId, finding.Confidence);
        var level = FloorLevelForConfidence(LevelWarning, finding.Confidence);
        var message = $"{finding.FunctionName} reads the json path '{finding.PathText}', which differs from the path '{finding.FirstPathText}' used earlier in the same query only in letter case - on a json column the engine parses both through one case-insensitive path cache, so the later path is evaluated as the first one and returns that key's value. Whether the result differs depends on the keys the documents hold.";

        return BuildResult(ruleId, level, message, finding.SourcePath, finding.Line, finding.Column);
    }

    private static SarifResult ToResult(JsonObjectKeyNotSupportedFinding finding)
    {
        var ruleId = SarifRuleCatalog.RuleId(SarifRuleCatalog.JsonObjectKeyNotSupportedRuleId, finding.Confidence);
        var level = FloorLevelForConfidence(LevelWarning, finding.Confidence);
        var message = $"JSON_OBJECT ... RETURNING json uses the {finding.KeyType} key '{finding.KeyText}', a key type the json constructor does not support - the engine accepts it with no error and writes the literal key \"KeyNotSupported\" instead of the key value, where the same call without RETURNING json writes the key as text.";

        return BuildResult(ruleId, level, message, finding.SourcePath, finding.Line, finding.Column);
    }

    private static SarifResult ToResult(JsonReturningFloatRoundedFinding finding)
    {
        var ruleId = SarifRuleCatalog.RuleId(SarifRuleCatalog.JsonReturningFloatRoundedRuleId, finding.Confidence);
        var level = FloorLevelForConfidence(LevelWarning, finding.Confidence);
        var message = $"{finding.FunctionName} ... RETURNING json stores the {finding.ArgumentType} value '{finding.ArgumentText}' as numeric(38,10) - fractional digits past the tenth are rounded away and a magnitude of 1e28 or more raises an overflow error, where the same call without RETURNING json writes the full float text. Whether a stored value loses digits depends on the data.";

        return BuildResult(ruleId, level, message, finding.SourcePath, finding.Line, finding.Column);
    }

    private static SarifResult ToResult(UnistrUnpairedSurrogateFinding finding)
    {
        var ruleId = SarifRuleCatalog.RuleId(SarifRuleCatalog.UnistrUnpairedSurrogateRuleId, finding.Confidence);
        var level = FloorLevelForConfidence(LevelWarning, finding.Confidence);
        var message = $"UNISTR() escape sequence '{finding.EscapeSequence}' encodes an unpaired UTF-16 surrogate code point - the engine accepts this with no error and returns a value containing an ill-formed surrogate, silently, at evaluation, UTF-8 conversion, and JSON serialization alike.";

        return BuildResult(ruleId, level, message, finding.SourcePath, finding.Line, finding.Column);
    }

    private static SarifResult ToResult(RegexpReplaceBackreferenceFinding finding)
    {
        var ruleId = SarifRuleCatalog.RuleId(finding.RuleId, finding.Confidence);
        var level = FloorLevelForConfidence(LevelWarning, finding.Confidence);
        var message = finding.Kind == RegexpReplaceBackreferenceFindingKind.DollarToken
            ? $"REGEXP_REPLACE replacement string references a captured group with '{finding.Token}' - $ has no special meaning in a replacement string, so the token is accepted with no error and passed through into the output unchanged; only \\N substitutes a captured group."
            : finding.Token == "\\0"
                ? "REGEXP_REPLACE replacement string contains '\\0' - it does not substitute the whole match and is emitted literally into the output, with no error."
                : $"REGEXP_REPLACE replacement string references '{finding.Token}', but the pattern has no capturing group with that number - the reference is replaced with nothing, with no error.";

        return BuildResult(ruleId, level, message, finding.SourcePath, finding.Line, finding.Column);
    }

    private static SarifResult ToResult(RegexpDefaultCaseSensitiveOnCiColumnFinding finding)
    {
        var ruleId = SarifRuleCatalog.RuleId(SarifRuleCatalog.RegexpDefaultCaseSensitiveOnCiColumnRuleId, finding.Confidence);
        var level = FloorLevelForConfidence(LevelWarning, finding.Confidence);
        var message = $"{finding.FunctionName} on '{finding.TableQualifiedName}.{finding.ColumnName}' matches case-sensitively by default even though the column's collation is case-insensitive, silently missing rows that = or LIKE would match - only an explicit 'i' match_type flag restores case-insensitive matching.";

        return BuildResult(ruleId, level, message, finding.SourcePath, finding.Line, finding.Column);
    }

    private static SarifResult ToResult(RegexpAccentInsensitiveColumnFinding finding)
    {
        var ruleId = SarifRuleCatalog.RuleId(SarifRuleCatalog.RegexpAccentInsensitiveColumnRuleId, finding.Confidence);
        var level = FloorLevelForConfidence(LevelWarning, finding.Confidence);
        var message = $"{finding.FunctionName} on '{finding.TableQualifiedName}.{finding.ColumnName}' loses the column's accent-insensitive collation folding - no REGEXP_* match_type flag restores it, and no error is raised.";

        return BuildResult(ruleId, level, message, finding.SourcePath, finding.Line, finding.Column);
    }

    private static SarifResult ToResult(WeightlessLiteralFinding finding)
    {
        var ruleId = SarifRuleCatalog.RuleId(SarifRuleCatalog.WeightlessLiteralRuleId, finding.Confidence);
        var level = FloorLevelForConfidence(LevelWarning, finding.Confidence);
        var message = $"{finding.Comparison} on '{finding.TableQualifiedName}.{finding.ColumnName}' ({finding.CollationName}) compares against a literal whose characters carry no sort weight in this collation, so the engine treats them as absent - the predicate also matches the empty string and any other value made only of such characters, silently.";

        return BuildResult(ruleId, level, message, finding.SourcePath, finding.Line, finding.Column);
    }

    private static SarifResult ToResult(EditDistanceCappedComparisonFinding finding)
    {
        var ruleId = SarifRuleCatalog.RuleId(SarifRuleCatalog.EditDistanceCappedComparisonRuleId, finding.Confidence);
        var level = FloorLevelForConfidence(LevelWarning, finding.Confidence);
        var message = $"EDIT_DISTANCE(..., {finding.MaxDistance}) never returns more than {finding.MaxDistance}, so this comparison '{finding.Operator} {finding.Comparand}' is never true - the third argument caps the result instead of only bounding the work.";

        return BuildResult(ruleId, level, message, finding.SourcePath, finding.Line, finding.Column);
    }

    private static SarifResult ToResult(EditDistanceMultiByteVarcharFinding finding)
    {
        var ruleId = SarifRuleCatalog.RuleId(SarifRuleCatalog.EditDistanceMultiByteVarcharRuleId, finding.Confidence);
        var level = FloorLevelForConfidence(LevelWarning, finding.Confidence);
        var message = $"{finding.FunctionName} scores '{finding.ColumnName}' ({finding.CollationName}) byte-wise rather than by characters.";

        return BuildResult(ruleId, level, message, finding.SourcePath, finding.Line, finding.Column);
    }

    private static SarifResult ToResult(StringConcatNullFinding finding)
    {
        var ruleId = SarifRuleCatalog.RuleId(SarifRuleCatalog.StringConcatNullRuleId, finding.Confidence);
        var level = FloorLevelForConfidence(LevelWarning, finding.Confidence);
        var message = $"'{finding.TableQualifiedName}.{finding.ColumnName}' is nullable and concatenated with + with no ISNULL/COALESCE guard - unlike CONCAT(), + propagates a single NULL operand to NULL for the whole expression, silently, with no error.";

        return BuildResult(ruleId, level, message, finding.SourcePath, finding.Line, finding.Column);
    }

    private static SarifResult ToResult(SecurityPredicateIndexFinding finding)
    {

        var ruleId = SarifRuleCatalog.RuleId(SarifRuleCatalog.SecurityPredicateIndexRuleId, finding.Confidence);
        var level = FloorLevelForConfidence(LevelWarning, finding.Confidence);
        var columns = string.Join(", ", finding.FilteredColumns);
        var message = $"'{finding.TableQualifiedName}' is secured by RLS policy '{finding.PolicyQualifiedName}''s FILTER predicate '{finding.PredicateFunctionQualifiedName}', bound to column(s) {columns} - none of them leads an active index on this table, so this predicate is silently applied to every SELECT/UPDATE/DELETE against this table as a residual, per-row filter over a full scan rather than a seek.";
        if (finding.ConvertedIndexName is { } converted)
        {
            message = $"'{finding.TableQualifiedName}' is secured by RLS policy '{finding.PolicyQualifiedName}''s FILTER predicate '{finding.PredicateFunctionQualifiedName}', bound to column(s) {columns} - index '{converted}' cannot be seeked because the predicate converts the column to the parameter's type, so every statement on this table filters row by row. Match the parameter type to the column.";
        }

        return BuildResult(ruleId, level, message, finding.SourcePath, finding.Line, startColumn: null);
    }

    private static SarifResult ToResult(TemporalTableHistoryIndexGapFinding finding)
    {

        var ruleId = SarifRuleCatalog.RuleId(SarifRuleCatalog.TemporalTableHistoryIndexGapRuleId, finding.Confidence);
        var level = FloorLevelForConfidence(LevelWarning, finding.Confidence);
        var indexDisplay = finding.CurrentIndexName is null ? "an unnamed index" : $"'{finding.CurrentIndexName}'";
        var keyColumns = string.Join(", ", finding.KeyColumns);
        var message = $"{indexDisplay} on '{finding.CurrentTableQualifiedName}' ({keyColumns}) has no structurally matching index on its history table '{finding.HistoryTableQualifiedName}' - a FOR SYSTEM_TIME query that seeks the current side via this index cannot seek the history side on those columns, so it reads history rows through another access path and filters them afterwards.";

        return BuildResult(ruleId, level, message, finding.SourcePath, finding.Line, startColumn: null);
    }

    private static SarifResult ToResult(WindowFrameFinding finding)
    {

        var ruleId = SarifRuleCatalog.RuleId(SarifRuleCatalog.WindowFrameRuleId(finding.Kind), finding.Confidence);
        var level = FloorLevelForConfidence(LevelWarning, finding.Confidence);
        var message = finding.Kind switch
        {
            WindowFrameFindingKind.ImplicitDefaultRangeFrame =>
                "This window function has an ORDER BY but no explicit frame clause - T-SQL silently defaults this to a RANGE frame, oracle-confirmed to carry the same measured cost as writing RANGE explicitly.",
            WindowFrameFindingKind.ExplicitRangeFrame =>
                "A RANGE window frame makes the Window Spool keep its rows in a tempdb worktable instead of memory.",
            WindowFrameFindingKind.LargeRowsFrame =>
                "This window reaches far enough, or an unknown distance, so that the Window Spool keeps its rows in a tempdb worktable instead of memory.",
            _ => throw new ArgumentOutOfRangeException(nameof(finding), finding.Kind, null),
        };

        return BuildResult(ruleId, level, message, finding.SourcePath, finding.Line, finding.Column);
    }

    private static SarifResult ToResult(BoundedStringBuiltinTruncationFinding finding)
    {
        var ruleId = SarifRuleCatalog.RuleId(SarifRuleCatalog.BoundedStringBuiltinTruncationRuleId(finding.Kind), finding.Confidence);
        var level = FloorLevelForConfidence(LevelError, finding.Confidence);
        var message = finding.Kind switch
        {
            BoundedStringBuiltinTruncationFindingKind.ReplicateResultTruncated =>
                $"REPLICATE's result constant-folds to {finding.ComputedLength} bytes, over the non-MAX-typed result's {finding.CapBytes}-byte cap - oracle-confirmed the excess is silently truncated away, with no error.",
            BoundedStringBuiltinTruncationFindingKind.ReplaceResultTruncated =>
                $"REPLACE's result constant-folds to {finding.ComputedLength} bytes, over the non-MAX-typed result's {finding.CapBytes}-byte cap - oracle-confirmed the excess is silently truncated away, with no error.",
            BoundedStringBuiltinTruncationFindingKind.SpaceResultTruncated =>
                $"SPACE's requested {finding.ComputedLength}-character result is over its fixed {finding.CapBytes}-byte cap - oracle-confirmed the excess is silently truncated away, with no error.",
            BoundedStringBuiltinTruncationFindingKind.StuffResultTruncated =>
                $"STUFF's result constant-folds to {finding.ComputedLength} bytes, over the non-MAX-typed result's {finding.CapBytes}-byte cap - oracle-confirmed the excess is silently truncated away, with no error.",
            _ => throw new ArgumentOutOfRangeException(nameof(finding), finding.Kind, null),
        };

        return BuildResult(ruleId, level, message, finding.SourcePath, finding.Line, finding.Column);
    }

    private static SarifResult ToResult(TransactionHygieneFinding finding)
    {

        var ruleId = SarifRuleCatalog.RuleId(SarifRuleCatalog.TransactionHygieneRuleId(finding.Kind), finding.Confidence);
        var level = FloorLevelForConfidence(LevelWarning, finding.Confidence);
        var message =
            $"SET IMPLICIT_TRANSACTIONS ON silently opens a transaction at line {finding.BeginTransactionLine} with no matching BEGIN TRANSACTION - it reaches this point with no intervening COMMIT/ROLLBACK, leaving @@TRANCOUNT elevated by one on this path.";

        return BuildResult(ruleId, level, message, finding.SourcePath, finding.UnresolvedExitLine, finding.UnresolvedExitColumn);
    }

    private static SarifResult ToResult(OutputParameterFinding finding)
    {

        var ruleId = SarifRuleCatalog.RuleId(SarifRuleCatalog.OutputParameterRuleId, finding.Confidence);
        var level = FloorLevelForConfidence(LevelWarning, finding.Confidence);
        var message =
            $"OUTPUT parameter '{finding.ParameterName}' is not assigned on this path - the caller's own variable keeps the value it held before the call (not reset to NULL; when the parameter's type is narrower than the caller's variable the value is first cut or rounded to the parameter's type), so a reused caller variable can silently read stale data from a previous call.";

        return BuildResult(ruleId, level, message, finding.SourcePath, finding.UnresolvedExitLine, finding.UnresolvedExitColumn);
    }

    private static SarifResult ToResult(DatabaseConfigurationFinding finding)
    {

        var (ruleId, level, message) = finding.Kind switch
        {
            DatabaseConfigurationFindingKind.AutoCloseOn => (
                SarifRuleCatalog.DatabaseConfigurationRuleId(finding.Kind), LevelWarning,
                "AUTO_CLOSE is ON - the database's connection/buffer-pool state is torn down after the last connection closes and rebuilt from scratch on the next one, adding real latency to whichever connection happens to be first."),
            DatabaseConfigurationFindingKind.AutoCreateStatisticsOff => (
                SarifRuleCatalog.DatabaseConfigurationRuleId(finding.Kind), LevelWarning,
                "AUTO_CREATE_STATISTICS is OFF - the optimizer can no longer create a missing single-column statistics object on demand, so a predicate against an unstatted column compiles against a guessed cardinality instead of a real histogram."),
            DatabaseConfigurationFindingKind.AutoUpdateStatisticsOff => (
                SarifRuleCatalog.DatabaseConfigurationRuleId(finding.Kind), LevelWarning,
                "AUTO_UPDATE_STATISTICS is OFF - statistics are no longer refreshed automatically as data changes; they stay stale until a manual UPDATE STATISTICS, sp_updatestats or an index rebuild."),
            DatabaseConfigurationFindingKind.SpatialPersistedComputedColumnDisabledOnCompatibilityLevelChange => (
                SarifRuleCatalog.DatabaseConfigurationRuleId(finding.Kind), LevelWarning,
                $"{finding.AffectedObjectName} depends on {finding.Dependency}; SQL Server's own compatibility-change DMV reports that it will be disabled at compatibility level {finding.TargetCompatibilityLevel}."),
            _ => throw new ArgumentOutOfRangeException(nameof(finding)),
        };

        return BuildResult(ruleId, FloorLevelForConfidence(level, finding.Confidence), message, finding.DatabaseName, 1, null);
    }

    private static SarifResult ToResult(CompositeIndexLeadingColumnFinding finding)
    {

        var ruleId = SarifRuleCatalog.RuleId(finding.RuleId, finding.Confidence);
        var level = FloorLevelForConfidence(LevelWarning, finding.Confidence);
        var indexLabel = finding.IndexName ?? "(unnamed index)";
        var message = finding.UnboundHashKeyColumns is { } unbound
            ? $"Hash index {indexLabel} on {finding.TableQualifiedName} is keyed ({string.Join(", ", finding.IndexKeyColumns)}) and is usable only when every key column is compared for equality - this query constrains {finding.ViolatingColumnName} but never compares {string.Join(", ", unbound)} for equality, so the index cannot be used."
            : $"Index {indexLabel} on {finding.TableQualifiedName} is keyed ({string.Join(", ", finding.IndexKeyColumns)}) - this query constrains {finding.ViolatingColumnName} (key position {finding.ViolatingColumnPosition}) but never binds the leading key column {finding.IndexKeyColumns[0]} anywhere in the statement, and no other index on this table leads with {finding.ViolatingColumnName} either, so nothing here can seek {finding.ViolatingColumnName} through a real index.";

        return BuildResult(ruleId, level, message, finding.SourcePath, finding.Line, finding.Column);
    }

    private static SarifResult ToResult(LaterKeyPredicatesResidualFinding finding)
    {
        var ruleId = SarifRuleCatalog.RuleId(SarifRuleCatalog.LaterKeyPredicatesResidualRuleId, finding.Confidence);
        var level = FloorLevelForConfidence(LevelWarning, finding.Confidence);
        var plural = finding.ResidualColumnNames.Count > 1;
        var message =
            $"Index {finding.IndexName ?? "(unnamed index)"} on {finding.TableQualifiedName} is keyed ({finding.KeyColumnsWithDirection}): {finding.Consequence}, so the predicate{(plural ? "s" : string.Empty)} on {string.Join(", ", finding.ResidualColumnNames)} become{(plural ? string.Empty : "s")} residual predicate{(plural ? "s" : string.Empty)} in the plan, checked against every row the seek reads instead of narrowing the seek.";

        return BuildResult(ruleId, level, message, finding.SourcePath, finding.Line, finding.Column);
    }

    private static SarifResult ToResult(MissingStatisticsFinding finding)
    {
        var ruleId = SarifRuleCatalog.RuleId(SarifRuleCatalog.MissingStatisticsRuleId, finding.Confidence);
        var level = FloorLevelForConfidence(LevelWarning, finding.Confidence);
        var message =
            $"{finding.TableQualifiedName}.{finding.ColumnName} is constrained here by a resolved predicate, but no statistic on {finding.TableQualifiedName} covers it (single-column, or leading key of a multi-column statistic) - and the connected database has AUTO_CREATE_STATISTICS turned off, so the engine cannot create one on its own.";

        return BuildResult(ruleId, level, message, finding.SourcePath, finding.Line, finding.Column);
    }

    private static SarifResult ToResult(IndexHintFinding finding)
    {
        var ruleId = SarifRuleCatalog.RuleId(SarifRuleCatalog.IndexHintRuleId(finding.Kind), finding.Confidence);
        var message = finding.Kind switch
        {
            IndexHintFindingKind.HintedIndexNotSeekable =>
                $"INDEX hint on {finding.TableQualifiedName} forces index '{finding.HintedIndexName}', whose leading key column {finding.LeadingColumnName} has no seekable reference in this statement - oracle-confirmed this degrades the forced index to a full scan instead of a seek.",
            _ => throw new ArgumentOutOfRangeException(nameof(finding), finding.Kind, null),
        };
        var level = FloorLevelForConfidence(LevelWarning, finding.Confidence);

        return BuildResult(ruleId, level, message, finding.SourcePath, finding.Line, finding.Column);
    }

    private static SarifResult ToResult(DateFirstDependentWeekFunctionFinding finding)
    {
        var ruleId = SarifRuleCatalog.RuleId(SarifRuleCatalog.DateFirstDependentWeekFunctionRuleId, finding.Confidence);
        var message = $"{finding.FunctionName} with the '{finding.DatePart}' date part returns a different value depending on the session's DATEFIRST, which the caller's language sets - oracle-confirmed, the same date gives a different weekday number or week start under each of the seven DATEFIRST values, and nothing in this module fixes it.";
        return BuildResult(ruleId, FloorLevelForConfidence(LevelNote, finding.Confidence), message, finding.SourcePath, finding.Line, finding.Column);
    }

    private static SarifResult ToResult(AmbiguousDateLiteralConversionFinding finding)
    {
        var ruleId = SarifRuleCatalog.RuleId(SarifRuleCatalog.AmbiguousDateLiteralConversionRuleId, finding.Confidence);
        var message = $"'{finding.LiteralText}' is converted to a date/time type with no explicit style - oracle-confirmed the identical ambiguous literal resolves to a different real date depending purely on the session's own DATEFORMAT/LANGUAGE, with no SET DATEFORMAT statement required in this module.";
        return BuildResult(ruleId, FloorLevelForConfidence(LevelNote, finding.Confidence), message, finding.SourcePath, finding.Line, finding.Column);
    }

    private static SarifResult ToResult(CartesianJoinFinding finding)
    {
        var ruleId = SarifRuleCatalog.RuleId(SarifRuleCatalog.CartesianJoinRuleId(finding.Kind), finding.Confidence);
        var message = finding.Kind switch
        {
            CartesianJoinKind.AlwaysFalseInnerJoinPredicate =>
                $"The INNER JOIN between {finding.FirstTableQualifiedName} and {finding.SecondTableQualifiedName} has an ON predicate that provably never evaluates to TRUE - this join can never match any row.",
            CartesianJoinKind.JoinPredicateEmptyWithWhereClause =>
                $"The INNER JOIN between {finding.FirstTableQualifiedName} and {finding.SecondTableQualifiedName} has an ON predicate that, combined with the statement's WHERE clause, provably never holds at the same time - this join can never match any row.",
            CartesianJoinKind.NullTestArmLeavesNoJoinKey =>
                $"The join between {finding.FirstTableQualifiedName} and {finding.SecondTableQualifiedName} compares their keys only inside an OR with an IS NULL arm - there is no equality key, so neither a hash join nor a merge join is possible.",
            CartesianJoinKind.ExplicitCrossJoin =>
                $"{finding.FirstTableQualifiedName} and {finding.SecondTableQualifiedName} are combined via a CROSS JOIN with no predicate anywhere in the statement connecting the two - a true cartesian product.",
            _ =>
                $"{finding.FirstTableQualifiedName} and {finding.SecondTableQualifiedName} are combined via a comma-join with no predicate anywhere in the statement connecting the two - a true cartesian product.",
        };
        return BuildResult(ruleId, FloorLevelForConfidence(LevelWarning, finding.Confidence), message, finding.SourcePath, finding.Line, finding.Column);
    }

    private static SarifResult ToResult(TruncateSwallowedFinding finding)
    {
        var ruleId = SarifRuleCatalog.RuleId(SarifRuleCatalog.TruncateSwallowedRuleId, finding.Confidence);
        var message = "TRUNCATE TABLE inside a TRY block whose CATCH never THROWs/RAISERRORs - oracle-confirmed a TRUNCATE failure (e.g. a foreign key reference from another table, enabled or not, Msg 4712) is silently swallowed here with no error reaching the caller.";
        return BuildResult(ruleId, FloorLevelForConfidence(LevelWarning, finding.Confidence), message, finding.SourcePath, finding.Line, finding.Column);
    }

    private static SarifResult ToResult(UnindexedTempTableUsageFinding finding)
    {
        var ruleId = SarifRuleCatalog.RuleId(SarifRuleCatalog.UnindexedTempTableUsageRuleId(finding.Kind), finding.Confidence);
        var usageText = finding.Kind == UnindexedTempTableUsageKind.JoinOperand ? "joined" : "filtered by a WHERE predicate";
        var message = $"{finding.TempTableQualifiedName} is SELECT...INTO'd and later {usageText}, but no index was ever created on it - oracle-confirmed the temp table is read in full on every execution (Table Scan, or an Index Spool built over a full Table Scan when the predicate is correlated to an outer row) because no stored index exists to seek.";
        return BuildResult(ruleId, FloorLevelForConfidence(LevelWarning, finding.Confidence), message, finding.SourcePath, finding.UsageLine, finding.UsageColumn);
    }

    private static SarifResult ToResult(ViewOrderingFinding finding)
    {
        var ruleId = SarifRuleCatalog.RuleId(SarifRuleCatalog.ViewOrderingRuleId(finding.Kind), finding.Confidence);
        var message = finding.Kind switch
        {

            ViewOrderingFindingKind.TopPercentOrderByNeverLimits =>
                $"'{finding.ObjectQualifiedName}' uses TOP (100) PERCENT ... ORDER BY - 100 PERCENT never excludes a row, so this ORDER BY exists only to satisfy T-SQL's view-ordering grammar rule and is not guaranteed to any consumer that doesn't apply its own ORDER BY.",

            ViewOrderingFindingKind.OrderByNotGuaranteedToConsumer =>
                $"'{finding.ObjectQualifiedName}' uses a row-limiting TOP/OFFSET ... ORDER BY - the ORDER BY does decide which rows survive, but the final output order is not guaranteed to a consumer that doesn't apply its own ORDER BY.",
            _ => throw new ArgumentOutOfRangeException(nameof(finding), finding.Kind, null),
        };
        var baseLevel = finding.Kind == ViewOrderingFindingKind.TopPercentOrderByNeverLimits ? LevelWarning : LevelNote;
        var level = FloorLevelForConfidence(baseLevel, finding.Confidence);

        return BuildResult(ruleId, level, message, finding.SourcePath, finding.Line, finding.Column);
    }

    private static SarifResult ToResult(MultiReferencedCteFinding finding)
    {

        var ruleId = SarifRuleCatalog.RuleId(SarifRuleCatalog.MultiReferencedCteRuleId, finding.Confidence);
        var level = FloorLevelForConfidence(LevelWarning, finding.Confidence);
        var message = $"CTE '{finding.CteName}' is referenced {finding.ReferenceCount} times downstream of its own WITH clause - each reference independently re-runs the CTE's own defining query, SQL Server does not materialize it once and reuse it."
            + (finding.NonDeterministicColumn is { } random
                ? $" Column '{random}' is generated by a random function and read in more than one place, so each reference sees a different value: comparing it across references matches nothing and the results are silently wrong; materialize the CTE into a temp table first."
                : string.Empty);

        return BuildResult(ruleId, level, message, finding.SourcePath, finding.Line, startColumn: null);
    }

    private static SarifResult ToResult(UnparameterizedDynamicSqlFinding finding)
    {

        var ruleId = SarifRuleCatalog.RuleId(SarifRuleCatalog.UnparameterizedDynamicSqlRuleId(finding.Kind), finding.Confidence);
        var level = FloorLevelForConfidence(LevelWarning, finding.Confidence);
        var message = finding.Kind switch
        {
            UnparameterizedDynamicSqlFindingKind.ExecStringConcatenatesParameterizableValue =>
                "This EXEC(string) call concatenates a changing value into its SQL text instead of passing it through sp_executesql's own @params - each distinct value compiles its own cached plan.",
            _ => "This dynamic SQL call concatenates a changing value into its SQL text rather than a single fixed literal - each distinct value compiles its own cached plan.",
        };

        return BuildResult(ruleId, level, message, finding.SourcePath, finding.Line, startColumn: finding.Column);
    }

    private static SarifResult ToResult(IndexDesignFinding finding)
    {

        var ruleId = SarifRuleCatalog.RuleId(SarifRuleCatalog.IndexDesignRuleId(finding.Kind), finding.Confidence);

        var level = FloorLevelForConfidence(LevelError, finding.Confidence);

        return BuildResult(ruleId, level, finding.DetailText, finding.SourcePath, finding.Line, startColumn: null);
    }

    private static SarifResult ToResult(FloatEqualityFinding finding)
    {

        var ruleId = SarifRuleCatalog.RuleId(SarifRuleCatalog.FloatEqualityRuleId, finding.Confidence);
        var level = FloorLevelForConfidence(LevelError, finding.Confidence);
        var message = $"'{finding.TableQualifiedName}.{finding.ColumnName}' ({finding.TypeDisplay}) is compared with = in this predicate - IEEE-754 floating-point representation error means two values a person would call the same number can compare unequal, silently returning the wrong rows.";

        return BuildResult(ruleId, level, message, finding.SourcePath, finding.Line, startColumn: finding.Column);
    }

    private static SarifResult ToResult(DateTimeEqualityFinding finding)
    {
        var ruleId = SarifRuleCatalog.RuleId(SarifRuleCatalog.DateTimeEqualityRuleId, finding.Confidence);
        var level = FloorLevelForConfidence(LevelError, finding.Confidence);

        return BuildResult(ruleId, level, DateTimeEqualityText.Message(finding), finding.SourcePath, finding.Line, startColumn: finding.Column);
    }

    private static SarifResult ToResult(LevelSemanticsFinding finding)
    {
        var ruleId = SarifRuleCatalog.RuleId(finding.RuleId, finding.Confidence);
        var level = FloorLevelForConfidence(LevelWarning, finding.Confidence);

        return BuildResult(ruleId, level, LevelSemanticsText.Message(finding), finding.SourcePath, finding.Line, startColumn: finding.Column);
    }

    private static SarifResult ToResult(CompatibilityPerformanceFinding finding)
    {
        var ruleId = SarifRuleCatalog.RuleId(finding.RuleId, finding.Confidence);
        var level = FloorLevelForConfidence(LevelWarning, finding.Confidence);

        return BuildResult(ruleId, level, CompatibilityPerformanceText.Message(finding), finding.SourcePath, finding.Line, startColumn: finding.Column);
    }

    private static SarifResult ToResult(ExactApproximateComparisonFinding finding)
    {
        var ruleId = SarifRuleCatalog.RuleId(SarifRuleCatalog.ExactApproximateComparisonRuleId, finding.Confidence);
        var level = FloorLevelForConfidence(LevelError, finding.Confidence);
        var message = $"'{finding.ExactColumn}' ({finding.ExactTypeDisplay}) is compared with '{finding.ApproximateColumn}' ({finding.ApproximateTypeDisplay}) - the exact side is converted to the approximate type first, so distinct exact values beyond its precision compare as equal and the predicate silently returns the wrong rows.";

        return BuildResult(ruleId, level, message, finding.SourcePath, finding.Line, startColumn: finding.Column);
    }

    private static SarifResult ToResult(FloatOrderDependentAggregateFinding finding)
    {

        var ruleId = SarifRuleCatalog.RuleId(SarifRuleCatalog.FloatOrderDependentAggregateRuleId, finding.Confidence);
        var level = FloorLevelForConfidence(LevelWarning, finding.Confidence);
        var message = $"'{finding.TableQualifiedName}.{finding.ColumnName}' ({finding.TypeDisplay}) is passed to {finding.AggregateFunctionName}() - this aggregate's running result accumulates in an order that depends on plan shape, so the identical aggregate over identical data can return a different bit pattern across runs.";

        return BuildResult(ruleId, level, message, finding.SourcePath, finding.Line, startColumn: finding.Column);
    }

    private static SarifResult ToResult(IsNullReplacementValueTruncationFinding finding)
    {
        var ruleId = SarifRuleCatalog.RuleId(SarifRuleCatalog.IsNullReplacementValueTruncationRuleId, finding.Confidence);
        var level = FloorLevelForConfidence(LevelWarning, finding.Confidence);
        var message = $"ISNULL('{finding.CheckExpressionDisplay}' ({finding.CheckExpressionTypeDisplay}), '{finding.ReplacementValueDisplay}' ({finding.ReplacementValueTypeDisplay})): the result always takes the check expression's exact type - {WriteLossRiskText.Sentence(finding.Kind)}.";

        return BuildResult(ruleId, level, message, finding.SourcePath, finding.Line, startColumn: finding.Column);
    }

    private static SarifResult ToResult(DynamicDataMaskingFinding finding)
    {
        var ruleId = SarifRuleCatalog.RuleId(SarifRuleCatalog.DynamicDataMaskingRuleId(finding.Kind), finding.Confidence);
        var level = FloorLevelForConfidence(LevelWarning, finding.Confidence);
        var message = finding.Kind == DynamicDataMaskingFindingKind.PredicateExposure
            ? $"'{finding.TableQualifiedName}.{finding.ColumnName}' (masked with {finding.MaskingFunctionName}()) is used in a {finding.ContextDescription} - the engine evaluates this against the real underlying value regardless of masking, letting a caller without UNMASK infer the real value through the result."
            : $"'{finding.TableQualifiedName}.{finding.ColumnName}' (masked with {finding.MaskingFunctionName}()) is used inside a {finding.ContextDescription} - for a caller without UNMASK the whole expression's result silently collapses to the masking function's fixed sentinel instead of a real computed value.";

        return BuildResult(ruleId, level, message, finding.SourcePath, finding.Line, startColumn: finding.Column);
    }

    private static SarifResult ToResult(QueryAntiPatternFinding finding)
    {

        var baseLevel = finding.Kind switch
        {
            QueryAntiPatternFindingKind.TableVariableLowCompatEstimate => LevelError,
            QueryAntiPatternFindingKind.CountStarVariableExistenceCheck => LevelError,
            QueryAntiPatternFindingKind.ChecksumComparison => LevelError,

            _ => LevelWarning,
        };
        var ruleId = SarifRuleCatalog.RuleId(SarifRuleCatalog.QueryAntiPatternRuleId(finding.Kind), finding.Confidence);
        var level = FloorLevelForConfidence(baseLevel, finding.Confidence);

        return BuildResult(ruleId, level, finding.DetailText, finding.SourcePath, finding.Line, startColumn: finding.Column);
    }

    private static SarifResult ToResult(IndexCoverageFinding finding)
    {

        var ruleId = SarifRuleCatalog.RuleId(SarifRuleCatalog.IndexCoverageRuleId(finding.Kind), finding.Confidence);
        var level = FloorLevelForConfidence(LevelError, finding.Confidence);
        var message = $"'{finding.TableQualifiedName}' via index '{finding.IndexName ?? "<unnamed>"}' ({string.Join(", ", finding.IndexKeyColumns)}) does not cover ({string.Join(", ", finding.UncoveredColumns)}) - a matched row needs a Key/RID Lookup back to the base table.";

        return BuildResult(ruleId, level, message, finding.SourcePath, finding.Line, startColumn: finding.Column);
    }

    private static SarifResult ToResult(TriggerCorrectnessFinding finding)
    {

        var baseLevel = finding.Kind switch
        {
            TriggerCorrectnessFindingKind.MultiRowUnsafeSingleRowAssignment => LevelError,
            TriggerCorrectnessFindingKind.MultiRowUnsafeKeyedDml => LevelError,
            TriggerCorrectnessFindingKind.InsteadOfInsertFilteredNoRejectPath => LevelError,
            TriggerCorrectnessFindingKind.UpdateFunctionWithoutValueComparison => LevelWarning,
            _ => throw new ArgumentOutOfRangeException(nameof(finding), finding.Kind, "Unhandled TriggerCorrectnessFindingKind."),
        };
        var ruleId = SarifRuleCatalog.RuleId(SarifRuleCatalog.TriggerCorrectnessRuleId(finding.Kind), finding.Confidence);
        var level = FloorLevelForConfidence(baseLevel, finding.Confidence);

        return BuildResult(ruleId, level, finding.DetailText, finding.SourcePath, finding.Line, startColumn: finding.Column);
    }

    private static SarifResult ToResult(TempTableExecShapeFinding finding)
    {
        var ruleId = SarifRuleCatalog.RuleId(SarifRuleCatalog.TempTableExecShapeRuleId(finding.Kind), finding.Confidence);

        var typeLevel = FloorLevelForConfidence(LevelWarning, finding.Confidence);
        var typeMessage = $"INSERT INTO {finding.TempTableQualifiedName} EXEC {finding.ExecutedProcQualifiedName}: position {finding.ColumnPosition} ('{finding.ColumnName}', {finding.TempColumnTypeDisplay}) receives {finding.DescribedColumnTypeDisplay} from the executed proc's real result set - {WriteLossRiskText.Sentence(finding.WriteLoss!.Value)}.";
        return BuildResult(ruleId, typeLevel, typeMessage, finding.SourcePath, finding.Line, startColumn: finding.Column);
    }

    private static SarifResult ToResult(ExecResultSetsShapeFinding finding)
    {
        var ruleId = SarifRuleCatalog.RuleId(SarifRuleCatalog.ExecResultSetsShapeRuleId(finding.Kind), finding.Confidence);

        var typeLevel = FloorLevelForConfidence(LevelWarning, finding.Confidence);
        var typeMessage = $"EXEC {finding.ExecutedProcQualifiedName} WITH RESULT SETS: position {finding.ColumnPosition} ('{finding.ColumnName}', {finding.DeclaredColumnTypeDisplay}) receives {finding.DescribedColumnTypeDisplay} from the executed proc's real result set - {WriteLossRiskText.Sentence(finding.WriteLoss!.Value)}.";
        return BuildResult(ruleId, typeLevel, typeMessage, finding.SourcePath, finding.Line, startColumn: finding.Column);
    }

    private static SarifResult ToResult(WriteLossFinding finding)
    {
        var ruleId = SarifRuleCatalog.RuleId(SarifRuleCatalog.WriteLossRuleId(finding.Kind), finding.Confidence);
        var level = FloorLevelForConfidence(LevelWarning, finding.Confidence);
        var target = finding.TableQualifiedName is { } table ? $"{table}.{finding.ColumnName}" : finding.ColumnName;
        var action = finding.Target switch
        {
            WriteLossTarget.ExplicitConversion when finding.Kind == WriteLossKind.TextConversionPrecisionLoss =>
                $"'{target}' ({finding.SourceType}) is converted to text without a style",
            WriteLossTarget.ExplicitConversion when finding.Confidence == FindingConfidence.Low =>
                $"{finding.ColumnName} of a {finding.SourceType} value to {finding.TargetType} returns '*' when the number does not fit",
            WriteLossTarget.ExplicitConversion => $"{finding.ColumnName} to {finding.TargetType.Category} without a length keeps {finding.TargetType.Length} characters of a {finding.SourceType} value",
            WriteLossTarget.ConcatArgument => $"'{target}' ({finding.SourceType}) is converted to text by CONCAT",
            WriteLossTarget.FunctionArgument => $"'{target}' ({finding.SourceType}) {DescribeFunctionUse(finding.Kind)}",
            _ when finding.Kind == WriteLossKind.ConcatenationTruncation && finding.Confidence == FindingConfidence.Low =>
                $"'{target}' ({finding.TargetType}) is assigned a non-MAX string result that is cut at the byte limit when the data makes it longer",
            _ when finding.Kind == WriteLossKind.ConcatenationTruncation =>
                $"'{target}' ({finding.TargetType}) is assigned a concatenation whose bounded parts can reach {finding.SourceType.Length} characters",
            _ => $"'{target}' ({finding.TargetType}) is assigned a {finding.SourceType} value",
        };
        var message = $"{action} - {WriteLossRiskText.Sentence(finding.Kind)}.{DynamicSqlOriginNote(finding.DynamicSqlCallSite)}";

        return BuildResult(ruleId, level, message, finding.SourcePath, finding.Line, finding.ColumnPosition);
    }

    private static SarifResult ToResult(TvfFenceFinding finding)
    {

        var level = finding.Kind switch
        {
            TvfFenceFindingKind.CorrelatedApply or TvfFenceFindingKind.NestedUnderViewOrTvf => LevelError,
            _ => throw new ArgumentOutOfRangeException(nameof(finding), finding.Kind, "Unhandled TvfFenceFindingKind."),
        };
        level = FloorLevelForConfidence(level, finding.Confidence);
        var ruleId = SarifRuleCatalog.RuleId(SarifRuleCatalog.TvfFenceRuleId(finding.Kind), finding.Confidence);

        var message = finding.Kind switch
        {
            TvfFenceFindingKind.CorrelatedApply =>
                $"'{finding.FunctionQualifiedName}' ({finding.FunctionKind}) is CROSS/OUTER APPLYed with an argument correlated to {string.Join(", ", finding.CorrelatedOuterColumns ?? [])} - the body re-executes once per outer row; interleaved execution does not rescue this.",
            TvfFenceFindingKind.NestedUnderViewOrTvf =>
                $"'{finding.ReferencedObjectQualifiedName}' inherits an optimization fence from '{finding.FunctionQualifiedName}' ({finding.FunctionKind}) {finding.Depth} layer(s) down, introduced at {finding.OriginSourcePath}:{finding.OriginLine}.",
            _ => throw new ArgumentOutOfRangeException(nameof(finding), finding.Kind, "Unhandled TvfFenceFindingKind."),
        };
        message += DynamicSqlOriginNote(finding.DynamicSqlCallSite);

        return BuildResult(ruleId, level, message, finding.SourcePath, finding.Line, finding.Column);
    }

    private static SarifResult ToResult(ScalarUdfFinding finding)
    {

        var level = finding.Kind switch
        {
            ScalarUdfFindingKind.PredicateInvocation or ScalarUdfFindingKind.NestedUnderViewOrTvf => LevelError,
            ScalarUdfFindingKind.SchemaDependency => LevelWarning,
            ScalarUdfFindingKind.ProjectionInvocation => LevelNote,
            _ => throw new ArgumentOutOfRangeException(nameof(finding), finding.Kind, "Unhandled ScalarUdfFindingKind."),
        };

        if (finding.Inlineability == ScalarUdfInlineability.Inlineable)
        {
            level = DowngradeOneLevel(level);
        }

        level = FloorLevelForConfidence(level, finding.Confidence);
        var ruleId = SarifRuleCatalog.RuleId(SarifRuleCatalog.ScalarUdfRuleId(finding.Kind), finding.Confidence);

        var inlineNote = finding.Inlineability switch
        {
            ScalarUdfInlineability.Inlineable => " (inlined under SQL 2019+ FROID)",
            ScalarUdfInlineability.NotInlineable => finding.InlineabilityBlocker is { } blocker ? $" (not inlineable: {blocker})" : " (not inlineable)",
            _ => string.Empty,
        };
        var clrNote = finding.UdfKind == ScalarUdfKind.Clr
            ? finding.ClrDataAccess switch { true => " [CLR, data access]", false => " [CLR, no data access]", _ => " [CLR]" }
            : string.Empty;
        var foldNote = finding.ConstantArgumentsNotFolded ? " - non-schemabound, so even literal arguments are not constant-folded" : string.Empty;

        var message = finding.Kind switch
        {
            ScalarUdfFindingKind.PredicateInvocation =>
                $"Scalar UDF '{finding.FunctionQualifiedName}' is called in a {finding.Context} predicate - per-row execution, non-sargable{inlineNote}{clrNote}{foldNote}.",
            ScalarUdfFindingKind.NestedUnderViewOrTvf =>
                $"'{finding.ReferencedObjectQualifiedName}' inherits scalar UDF '{finding.FunctionQualifiedName}' {finding.Depth} layer(s) down, introduced at {finding.OriginSourcePath}:{finding.OriginLine} ({finding.Context}).",
            ScalarUdfFindingKind.SchemaDependency =>
                $"'{finding.ReferencedObjectQualifiedName}' has a {finding.SchemaDependencyKind} whose definition calls scalar UDF '{finding.FunctionQualifiedName}' - every query touching the table pays this cost{inlineNote}{clrNote}.",
            ScalarUdfFindingKind.ProjectionInvocation =>
                $"Scalar UDF '{finding.FunctionQualifiedName}' is called in {finding.Context} - per-row execution{inlineNote}{clrNote}{foldNote}.",
            _ => throw new ArgumentOutOfRangeException(nameof(finding), finding.Kind, "Unhandled ScalarUdfFindingKind."),
        };
        message += DynamicSqlOriginNote(finding.DynamicSqlCallSite);

        return BuildResult(ruleId, level, message, finding.SourcePath, finding.Line, finding.Column);
    }

    private static string DescribeTouchedObjectForSetOption(SetOptionFinding finding)
    {
        if (finding.TouchedObjectQualifiedName is not { } touched)
        {
            return string.Empty;
        }

        var indexKind = finding.TouchedIsComputedColumnIndex ? "computed column index" : "filtered index";
        var featureKind = finding.TouchedIsIndexedView ? "indexed view" : indexKind;
        var indexSuffix = finding.TouchedIndexName is { } idx ? $".{idx}" : string.Empty;
        return $" - touches {featureKind} '{touched}'{indexSuffix}";
    }

    private static string NotInConsequence(bool underDisjunction) => underDisjunction
        ? "so this branch of the condition is never TRUE"
        : "so the whole predicate evaluates to UNKNOWN and silently returns zero rows";

    private static string NotForReplicationNote(bool notForReplication) =>
        notForReplication
            ? " The constraint is declared NOT FOR REPLICATION, which the engine never trusts: WITH CHECK CHECK CONSTRAINT does not change that, only removing NOT FOR REPLICATION does."
            : string.Empty;

    private static string FloorLevelForConfidence(string level, FindingConfidence confidence) =>
        confidence == FindingConfidence.High ? level : LevelNote;

    private static string DowngradeOneLevel(string level) => level switch
    {
        LevelError => LevelWarning,
        LevelWarning => LevelNote,
        _ => LevelNote,
    };

    private const string TierProven = "Proven";
    private const string TierContextual = "Contextual";
    private const string TierAdvisory = "Advisory";

    private static string DetermineTier(string level) => level switch
    {
        LevelError => TierProven,
        LevelWarning => TierContextual,
        _ => TierAdvisory,
    };

    private static string IndexedDisplay(bool? indexed) => indexed is { } value ? value.ToString() : "unknown";

    private static string DynamicSqlOriginNote(SourceSpan? callSite) =>
        callSite is { } span ? $" (via dynamic SQL executed at {span.SourcePath}:{span.Line})" : string.Empty;

    private static List<SarifResult> AnnotateDynamicSqlOrigins(List<SarifResult> results, ScanReport report)
    {
        var callSitesByLocation = new Dictionary<(string Uri, int Line, int Column), SourceSpan>();
        foreach (var finding in report.FindingsByRuleId.Values.SelectMany(findings => findings))
        {
            if (finding is IRelocatableFinding { DynamicSqlCallSite: { } callSite } relocatable)
            {
                callSitesByLocation[(ToUri(relocatable.SourcePath), relocatable.Line, relocatable.PositionColumn)] = callSite;
            }
        }

        if (callSitesByLocation.Count == 0)
        {
            return results;
        }

        return results.ConvertAll(result =>
        {
            var region = result.Locations.Count > 0 ? result.Locations[0].PhysicalLocation : null;
            if (region is null || !callSitesByLocation.TryGetValue(
                    (region.ArtifactLocation.Uri, region.Region.StartLine, region.Region.StartColumn ?? 0), out var callSite))
            {
                return result;
            }

            var note = DynamicSqlOriginNote(callSite);
            return result.Message.Text.Contains(note, StringComparison.Ordinal)
                ? result
                : result with { Message = result.Message with { Text = result.Message.Text + note } };
        });
    }

    private static string DescribeTransformationSite(TransformationSite site) =>
        site.SourcePath is null ? site.Description : $"{site.Description} at {site.SourcePath}:{site.Line}";

    private static string DescribeFunctionUse(WriteLossKind kind) => kind switch
    {
        WriteLossKind.LikeRangeMatchesBeyondAscii => "is matched against a pattern character range",
        WriteLossKind.StrOutputLoss => "is formatted by STR",
        WriteLossKind.PercentileContRounding => "is ordered by PERCENTILE_CONT",
        WriteLossKind.ProductScaleNarrowing => "is multiplied by PRODUCT",
        WriteLossKind.BinaryChecksumIgnoredArgument => "is passed to BINARY_CHECKSUM",
        WriteLossKind.FormatMinutesAsMonth => "is formatted by FORMAT",
        WriteLossKind.FormatMessageTruncation => "is formatted by FORMATMESSAGE",
        WriteLossKind.JsonValueNull => "is read by JSON_VALUE",
        WriteLossKind.OpenJsonTruncation => "is shredded by OPENJSON",
        WriteLossKind.MoneyDivision => "takes part in a money division",
        WriteLossKind.DateAddFractionDropped => "is the number added by DATEADD",
        WriteLossKind.DateAddNoEffect => "is advanced by DATEADD",
        WriteLossKind.DecimalScaleCut => "takes part in decimal arithmetic",
        WriteLossKind.PowerResultTruncated => "is raised with POWER",
        WriteLossKind.ShiftClearsAllBits => "is shifted",
        WriteLossKind.CharacterCodeNull => "is used as a character code",
        WriteLossKind.TryConversionNullUnderNumericRoundAbort => "is converted to fewer decimal places by TRY_CAST or TRY_CONVERT",
        _ => "is passed to QUOTENAME",
    };

    private static string DescribeIndexNote(PredicateOperand.Column column) => column.Indexed switch
    {
        true => column.IndexName is { } indexName ? $", indexed ({indexName})" : ", indexed",
        false => ", not indexed",
        null => ", indexed status unresolved",
    };

    private static string DescribeDepth(int depth)
    {
        if (depth == 0)
        {
            return string.Empty;
        }

        var layerWord = depth == 1 ? "layer" : "layers";
        return $" (inherited through {depth} view {layerWord})";
    }

    private static SarifResult BuildResult(string ruleId, string level, string message, string sourcePath, int line, int? startColumn)
    {
        if (RulePrecisionLedger.CapsConfidence(ruleId))
        {
            ruleId = SarifRuleCatalog.RuleId(ruleId, FindingConfidence.Low);
            level = FloorLevelForConfidence(level, FindingConfidence.Low);
        }

        return new(
            ruleId,
            level,
            new SarifMessage(message),
            [new SarifLocation(new SarifPhysicalLocation(new SarifArtifactLocation(ToUri(sourcePath)), new SarifRegion(line, startColumn)))],
            new SarifResultProperties(DetermineTier(level)));
    }

    private static string ToUri(string sourcePath)
    {
        var normalized = sourcePath.Replace('\\', '/');
        if (Path.IsPathRooted(sourcePath))
        {
            return Uri.TryCreate(normalized, UriKind.Absolute, out var absolute)
                ? absolute.AbsoluteUri
                : "file://" + string.Join('/', normalized.Split('/').Select(Uri.EscapeDataString));
        }

        return string.Join('/', normalized.Split('/').Select(Uri.EscapeDataString));
    }
}
