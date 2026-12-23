using SilentScan.Core.Optimizer.Engine.Rules;

namespace SilentScan.Core.Optimizer.Engine;

public sealed class EngineRuleRegistry
{
    private readonly List<IEngineRule> _rules = [];

    public IReadOnlyList<IEngineRule> Rules => _rules;

    public void Register(IEngineRule rule)
    {
        ArgumentNullException.ThrowIfNull(rule);
        rule.RuleId = _rules.Count;
        _rules.Add(rule);
    }

    public List<IEngineRule> GetMatchingRules(EngineGroupExpr expr, EngineRuleKind kind, EngineStages stage, EngineRuleContext context)
    {
        var list = new List<IEngineRule>();
        foreach (var rule in _rules)
        {
            if (rule.Kind == kind && (rule.Stages & stage) != 0 && rule.Matches(expr, context))
            {
                list.Add(rule);
            }
        }

        list.Sort((a, b) => b.Promise(expr, context).CompareTo(a.Promise(expr, context)));
        return list;
    }

    public IReadOnlyList<(EngineGroupExpr Expr, IEngineRule Rule)> GetImplementationMoves(IReadOnlyList<EngineGroupExpr> expressions, EngineStages stage, EngineRuleContext context)
    {
        var moves = expressions
            .Reverse()
            .SelectMany(expr => _rules
                .Where(rule => rule.Kind == EngineRuleKind.Implementation && (rule.Stages & stage) != 0 && rule.Matches(expr, context))
                .Select(rule => (Expr: expr, Rule: rule, Promise: rule.Promise(expr, context))))
            .Where(move => move.Promise > 0)
            .ToList();
        JoinImplementationPromise.SortByPromise(moves, move => move.Promise);
        return moves.ConvertAll(move => (move.Expr, move.Rule));
    }

    public static EngineRuleRegistry CreateDefault()
    {
        var registry = new EngineRuleRegistry();

        registry.Register(new LeftOuterToInnerRule());
        registry.Register(new SelectPushThroughJoinRule());
        registry.Register(new SelectOnSequenceProjectRule());
        registry.Register(new MergeStackedSelectsRule());
        registry.Register(new JoinCommuteRule());
        registry.Register(new JoinAssociativityRule());
        registry.Register(new FojToLojUnionLasjRule());
        registry.Register(new GbAggBeforeJoinRule());
        registry.Register(new GbAggBelowUnionAllRule());
        registry.Register(new GbAggJoinToSemiJoinRule());
        registry.Register(new GbAggOnEmptyRule());
        registry.Register(new RedundantDistinctRemovalRule());
        registry.Register(new ApplyDecorrelationRule());
        registry.Register(new JoinToApplyRule());
        registry.Register(new IndexedViewSubstitutionRule());
        registry.Register(new ExpandDistinctGbAggRule());
        registry.Register(new PullProjectOverTopRule());
        registry.Register(new PushTopBelowUnionAllRule());
        registry.Register(new SimplifyJoinWithEmptyRule());

        registry.Register(new ConstTableScanRule());
        registry.Register(new GetToScanRule());
        registry.Register(new SelectToFilteredIndexSeekRule());
        registry.Register(new SelectToIndexSeekRule());
        registry.Register(new SelectToIndexUnionRule());
        registry.Register(new ProjectToComputeScalarRule());
        registry.Register(new JoinToNestedLoopsRule());
        registry.Register(new JoinToMergeJoinRule());
        registry.Register(new JoinToHashJoinRule());
        registry.Register(new ParallelJoinExchangeRule());
        registry.Register(new AdaptiveJoinRule());
        registry.Register(new GroupByToAggregateRule());
        registry.Register(new LocalGlobalAggregateRule());
        registry.Register(new SequenceProjectToWindowRule());
        registry.Register(new WindowSortElisionRule());
        registry.Register(new BatchModeWindowRule());
        registry.Register(new SpoolToPhysicalSpoolRule());
        registry.Register(new TopOverSortToTopNSortRule());
        registry.Register(new TopToPhysicalTopRule());
        registry.Register(new SortToPhysicalSortRule());
        registry.Register(new UnionAllToConcatRule());
        registry.Register(new PlannedAccessRule());
        registry.Register(new UnionArmsToConcatRule());
        registry.Register(new JoinIdxToHashJoinRule());
        registry.Register(new JoinIdxToMergeJoinRule());
        registry.Register(new ProbeFilterScanRule());
        registry.Register(new SemiJoinToInnerOverDistinctRule());

        return registry;
    }
}
