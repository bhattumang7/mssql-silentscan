using Microsoft.SqlServer.TransactSql.ScriptDom;
using SilentScan.Core.Catalog;
using SilentScan.Core.Common;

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
    bool AssumeCorrelatedDistinctValues = false)
{
    public static CardinalityModelOptions Legacy(int compatibilityLevel = 110) => new(
        Estimator: CardinalityEstimator.Legacy,
        EffectiveCompatibilityLevel: compatibilityLevel,
        QueryOptimizerHotfixesEnabled: false,
        FilterStrategy: FilterCombinationStrategy.Independence,
        AssumeJoinPredicateDependsOnFilters: true,
        DisableAscendingKeyLogic: false,
        DisableOneRowFloor: false,
        DeferredTableVariableCompilation: compatibilityLevel >= 150);

    public static CardinalityModelOptions New(int compatibilityLevel = 160) => new(
        Estimator: CardinalityEstimator.New,
        EffectiveCompatibilityLevel: compatibilityLevel,
        QueryOptimizerHotfixesEnabled: false,
        FilterStrategy: FilterCombinationStrategy.ExponentialBackoff,
        AssumeJoinPredicateDependsOnFilters: false,
        DisableAscendingKeyLogic: false,
        DisableOneRowFloor: false,
        DeferredTableVariableCompilation: compatibilityLevel >= 150);

    public static CardinalityModelOptions From(DatabaseCatalog catalog, IList<OptimizerHint>? hints = null)
    {
        ArgumentNullException.ThrowIfNull(catalog);
        var env = OptimizerEnvironment.From(catalog);
        var model = env.ForStatement(hints ?? []);

        var level = model.OptimizerLevel ?? catalog.CompatibilityLevel ?? 160;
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
            && (StatementHints.UsesHint(effectiveHints, "ASSUME_CORRELATED_DISTINCT_VALUES")
                || model.TraceFlagActive(10074) == Knowledge.Yes);

        var deferredTv = ResolveDeferredTableVariableCompilation(catalog, model, effectiveHints, model.PreOptimizerLevel ?? level);

        return new CardinalityModelOptions(
            Estimator: estimator,
            EffectiveCompatibilityLevel: level,
            QueryOptimizerHotfixesEnabled: hotfixes,
            FilterStrategy: filterStrategy,
            AssumeJoinPredicateDependsOnFilters: joinDependsOnFilters,
            DisableAscendingKeyLogic: disableAscendingKey,
            DisableOneRowFloor: disableOneRowFloor,
            DeferredTableVariableCompilation: deferredTv,
            AssumeCorrelatedDistinctValues: correlatedDistinct);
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

        if (StatementHints.UsesHint(hints, "FORCE_DEFERRED_COMPILATION_TV")
            || model.TraceFlagActive(11034) == Knowledge.Yes)
        {
            return true;
        }

        if (model.TraceFlagActive(11033) == Knowledge.Yes)
        {
            return false;
        }

        return preOptimizerLevel >= 150;
    }
}
