using SilentScan.Core.Reporting.RuleHarness.Adapters;

namespace SilentScan.Core.Reporting.RuleHarness;

public static class RuleRegistry
{
    public static IReadOnlyList<IRule> All { get; } =
    [
        new CompositeIndexLeadingColumnRule(),
        new LaterKeyPredicatesResidualRule(),
        new MissingStatisticsRule(),
        new AmbiguousDateLiteralConversionRule(),
        new CartesianJoinRule(),
        new OuterJoinPredicateCollapseRule(),
        new OrAcrossColumnsRule(),
        new WindowPartitionVariableRule(),
        new TruncateSwallowedRule(),
        new CatchAllPredicateRule(),
        new BareTopNoOrderByRule(),
        new StringAggMissingOrderRule(),
        new ForXmlPathMissingOrderRule(),
        new JsonArrayAggMissingOrderRule(),
        new JsonObjectDuplicateKeyRule(),
        new EditDistanceCappedComparisonRule(),
        new UnistrUnpairedSurrogateRule(),
        new RegexpReplaceBackreferenceRule(),
        new RegexpDefaultCaseSensitiveOnCiColumnRule(),
        new RegexpAccentInsensitiveColumnRule(),
        new WeightlessLiteralRule(),
        new StringConcatNullRule(),
        new TvfCallArgumentMismatchRule(),
        new ParameterReassignmentPredicateRule(),
        new NotInNullableSubqueryRule(),
        new NonUniqueUpdateSourceRule(),
        new CheckConstraintPredicateContradictionRule(),
        new FloatEqualityPredicateRule(),
        new ExactApproximateComparisonRule(),
        new DateTimeEqualityRule(),
        new LevelSemanticsRule(),
        new CompatibilityPerformanceRule(),
        new FloatOrderDependentAggregateRule(),
        new IsNullReplacementValueTruncationRule(),
        new IndexCoverageRule(),
        new SelfReferencingDmlRule(),
        new TransactionHygieneRule(),
        new DynamicDataMaskingRule(),

        new WindowFrameRule(),
        new BoundedStringBuiltinTruncationRule(),
        new ViewOrderingRule(),
        new IndexHintRule(),
        new DeprecatedSyntaxRule(),
        new ControlFlowRiskRule(),
        new QueryAntiPatternRule(),
        new TriggerCorrectnessRule(),
        new ForcedSerialRule(),
        new SetOptionRule(),

        new PartialCompositeForeignKeyJoinRule(),
        new MultiReferencedCteRule(),
        new OutputParameterRule(),
        new UnindexedTempTableUsageRule(),

        new AnsiPaddingOffColumnRule(),
        new ProcCallArgumentMismatchRule(),
        new ProcCallTableValuedArgumentMismatchRule(),
        new SpExecuteSqlParameterMismatchRule(),
        new MaxTypedColumnRule(),
        new MemoryOptimizedSchemaOnlyDurabilityRule(),
        new UntrustedConstraintRule(),
        new CheckConstraintRule(),
        new SecurityPredicateIndexRule(),
        new TemporalTableHistoryIndexGapRule(),


        new TvfFenceRule(),
        new ScalarUdfRule(),
    ];
}
