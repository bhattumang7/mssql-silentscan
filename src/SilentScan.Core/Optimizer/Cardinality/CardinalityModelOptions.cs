using Microsoft.SqlServer.TransactSql.ScriptDom;
using SilentScan.Core.Catalog;
using SilentScan.Core.Common;
using SilentScan.Core.Optimizer.Engine.Cardinality;

namespace SilentScan.Core.Optimizer.Cardinality;

public enum FilterCombinationStrategy
{
    ExponentialBackoff,
    Independence,
    MinSelectivity,
}

public sealed record CardinalityModelOptions(
    CardinalityEstimator Estimator,
    int EffectiveCompatibilityLevel,
    bool QueryOptimizerHotfixesEnabled,
    FilterCombinationStrategy FilterStrategy,
    bool AssumeJoinPredicateDependsOnFilters,
    bool DisableAscendingKeyLogic = false,
    bool DisableOneRowFloor = false,
    bool DeferredTableVariableCompilation = true,
    bool AssumeCorrelatedDistinctValues = false,
    bool UseFineHistogramJoinAlignment = false,
    bool DisableRedundantFilterJoinAdjustment = false,
    bool ForceMstvfOneRow = false,
    double? MstvfRowOverride = null,
    bool InterleavedExecutionEnabled = true,
    bool IsLegacyCeForcedByEnvironment = false,
    bool? ScopedLegacyCardinalityEstimation = null,
    bool StringSummaryRangeEstimation = false,
    bool ContainmentHistogramWalk = false)
{
    internal HistogramWalkerKind HistogramWalker =>
        ContainmentHistogramWalk ? HistogramWalkerKind.ContainmentBased
        : UseFineHistogramJoinAlignment ? HistogramWalkerKind.Linear
        : HistogramWalkerKind.Coarse;

    public int IntervalTranslationLevel =>
        QueryOptimizerHotfixesEnabled ? Math.Max(170, EffectiveCompatibilityLevel) : EffectiveCompatibilityLevel;

    public static CardinalityModelOptions Legacy(int compatibilityLevel = 110) => new(
        Estimator: CardinalityEstimator.Legacy,
        EffectiveCompatibilityLevel: compatibilityLevel,
        QueryOptimizerHotfixesEnabled: false,
        FilterStrategy: FilterCombinationStrategy.Independence,
        AssumeJoinPredicateDependsOnFilters: true,
        DisableAscendingKeyLogic: false,
        DisableOneRowFloor: false,
        DeferredTableVariableCompilation: compatibilityLevel >= 150,
        UseFineHistogramJoinAlignment: true,
        InterleavedExecutionEnabled: compatibilityLevel >= 140);

    public static CardinalityModelOptions New(int compatibilityLevel = 160) => new(
        Estimator: CardinalityEstimator.New,
        EffectiveCompatibilityLevel: compatibilityLevel,
        QueryOptimizerHotfixesEnabled: false,
        FilterStrategy: FilterCombinationStrategy.ExponentialBackoff,
        AssumeJoinPredicateDependsOnFilters: false,
        DisableAscendingKeyLogic: false,
        DisableOneRowFloor: false,
        DeferredTableVariableCompilation: compatibilityLevel >= 150,
        UseFineHistogramJoinAlignment: false,
        InterleavedExecutionEnabled: compatibilityLevel >= 140);

    public static CardinalityModelOptions From(DatabaseCatalog catalog, IList<OptimizerHint>? hints = null)
    {
        ArgumentNullException.ThrowIfNull(catalog);
        var env = OptimizerEnvironment.From(catalog);
        var model = env.ForStatement(hints ?? []);

        var level = model.OptimizerLevel ?? catalog.CompatibilityLevel ?? 160;
        var preLevel = model.PreOptimizerLevel ?? level;
        var estimator = model.Estimator ?? (level >= 120 ? CardinalityEstimator.New : CardinalityEstimator.Legacy);
        var hotfixes = model.HotfixSwitch == Knowledge.Yes;
        var effectiveHints = model.EffectiveHints;

        var filterStrategy = ResolveFilterStrategy(estimator, model, effectiveHints);
        var joinDependsOnFilters = estimator == CardinalityEstimator.Legacy
            || StatementHints.UsesHint(effectiveHints, "ASSUME_JOIN_PREDICATE_DEPENDS_ON_FILTERS")
            || model.TraceFlagActive(9476) == Knowledge.Yes;

        var disableAscendingKey = model.TraceFlagActive(9489) == Knowledge.Yes;
        var disableOneRowFloor = model.TraceFlagActive(9473) == Knowledge.Yes;
        var correlatedDistinct = estimator == CardinalityEstimator.New
            && (model.TraceFlagActive(10074) == Knowledge.Yes
                || StatementHints.UsesHint(effectiveHints, "ASSUME_CORRELATED_DISTINCT_VALUES"));

        var deferredTv = ResolveDeferredTableVariableCompilation(catalog, model, effectiveHints, preLevel);
        var useFineAlignment = estimator == CardinalityEstimator.Legacy
            || model.TraceFlagActive(9474) == Knowledge.Yes
            || model.TraceFlagActive(9478) == Knowledge.Yes
            || model.TraceFlagActive(9480) == Knowledge.Yes;
        var disableRedundantFilterJoinAdj = model.TraceFlagActive(9491) == Knowledge.Yes;
        var forceMstvfOneRow = estimator == CardinalityEstimator.New && model.TraceFlagActive(9488) == Knowledge.Yes;
        double? mstvfOverride = MultiStatementFunctionRowOverride(model, estimator);
        var interleavedExecution = preLevel >= 140
            && !catalog.IsScopedConfigurationDisabled("INTERLEAVED_EXECUTION_TVF")
            && !StatementHints.UsesHint(effectiveHints, "DISABLE_INTERLEAVED_EXECUTION_TVF")
            && model.TraceFlagActive(11005) != Knowledge.Yes
            && !InterleavedExecutionGate.ParameterSniffingDisabled(model, catalog);

        return new CardinalityModelOptions(
            Estimator: estimator,
            EffectiveCompatibilityLevel: level,
            QueryOptimizerHotfixesEnabled: hotfixes,
            FilterStrategy: filterStrategy,
            AssumeJoinPredicateDependsOnFilters: joinDependsOnFilters,
            DisableAscendingKeyLogic: disableAscendingKey,
            DisableOneRowFloor: disableOneRowFloor,
            DeferredTableVariableCompilation: deferredTv,
            AssumeCorrelatedDistinctValues: correlatedDistinct,
            UseFineHistogramJoinAlignment: useFineAlignment,
            DisableRedundantFilterJoinAdjustment: disableRedundantFilterJoinAdj,
            ForceMstvfOneRow: forceMstvfOneRow,
            MstvfRowOverride: mstvfOverride,
            InterleavedExecutionEnabled: interleavedExecution,
            IsLegacyCeForcedByEnvironment: (catalog.LegacyCardinalityEstimationEnabled == true || model.TraceFlagActive(9481) == Knowledge.Yes)
                && model.TraceFlagActive(2312) != Knowledge.Yes,
            ScopedLegacyCardinalityEstimation: catalog.LegacyCardinalityEstimationEnabled,
            StringSummaryRangeEstimation: model.TraceFlagActive(9490) == Knowledge.Yes,
            ContainmentHistogramWalk: model.TraceFlagActive(9480) == Knowledge.Yes);
    }

    private static FilterCombinationStrategy ResolveFilterStrategy(
        CardinalityEstimator estimator,
        StatementOptimizerModel model,
        IList<OptimizerHint> hints)
    {
        if (estimator == CardinalityEstimator.Legacy)
        {
            var legacyMin = model.TraceFlagActive(4137) == Knowledge.Yes
                || StatementHints.UsesHint(hints, "ASSUME_MIN_SELECTIVITY_FOR_FILTER_ESTIMATES");
            return legacyMin ? FilterCombinationStrategy.MinSelectivity : FilterCombinationStrategy.Independence;
        }

        if (StatementHints.UsesHint(hints, "ASSUME_PARTIAL_CORRELATION_FOR_FILTER_ESTIMATES"))
        {
            return FilterCombinationStrategy.ExponentialBackoff;
        }

        if (StatementHints.UsesHint(hints, "ASSUME_MIN_SELECTIVITY_FOR_FILTER_ESTIMATES")
            || model.TraceFlagActive(9471) == Knowledge.Yes)
        {
            return FilterCombinationStrategy.MinSelectivity;
        }

        if (StatementHints.UsesHint(hints, "ASSUME_FULL_INDEPENDENCE_FOR_FILTER_ESTIMATES")
            || model.TraceFlagActive(9472) == Knowledge.Yes)
        {
            return FilterCombinationStrategy.Independence;
        }

        return FilterCombinationStrategy.ExponentialBackoff;
    }

    private static bool ResolveDeferredTableVariableCompilation(
        DatabaseCatalog catalog,
        StatementOptimizerModel model,
        IList<OptimizerHint> hints,
        int preOptimizerLevel)
    {
        if (StatementHints.UsesHint(hints, "DISABLE_DEFERRED_COMPILATION_TV")
            || catalog.IsScopedConfigurationDisabled("DEFERRED_COMPILATION_TV"))
        {
            return false;
        }

        if (model.TraceFlagActive(11034) == Knowledge.Yes
            || StatementHints.UsesHint(hints, "FORCE_DEFERRED_COMPILATION_TV"))
        {
            return true;
        }

        if (model.TraceFlagActive(11033) == Knowledge.Yes)
        {
            return false;
        }

        return preOptimizerLevel >= 150;
    }

    private static double? MultiStatementFunctionRowOverride(StatementOptimizerModel model, CardinalityEstimator estimator)
    {
        if (model.TraceFlagActive(2386) == Knowledge.Yes)
        {
            return 10000.0;
        }

        if (estimator == CardinalityEstimator.Legacy && model.TraceFlagActive(2385) == Knowledge.Yes)
        {
            return 100.0;
        }

        return model.TraceFlagActive(2384) == Knowledge.Yes ? 3.0 : null;
    }
}
