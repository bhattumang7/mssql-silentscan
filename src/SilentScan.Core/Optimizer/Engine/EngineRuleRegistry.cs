using SilentScan.Core.Optimizer.Engine.Rules;
using SilentScan.Core.Optimizer.Ir;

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
            if (rule.Kind == kind && (rule.Stages & stage) != 0 && !EngineRuleIds.IsSwitchedOff(rule, context.Memo.JoinRulesOff) && rule.Matches(expr, context))
            {
                list.Add(rule);
            }
        }

        list.Sort((a, b) => b.Promise(expr, context).CompareTo(a.Promise(expr, context)));
        return list;
    }

    public IReadOnlyList<(EngineGroupExpr Expr, IEngineRule Rule)> GetImplementationMoves(IReadOnlyList<EngineGroupExpr> expressions, EngineStages stage, EngineRuleContext context)
    {
        var moves = new List<ImplementationMove>();
        var offersEnforcers = true;
        foreach (var expr in expressions.Reverse())
        {
            var join = expr.Op as RelJoin;
            var listed = new List<(int Id, int Promise, IEngineRule? Rule)>();
            foreach (var rule in _rules)
            {
                if (rule.Kind != EngineRuleKind.Implementation
                    || (rule.Stages & stage) == 0
                    || EngineRuleIds.IsSwitchedOff(rule, context.Memo.JoinRulesOff))
                {
                    continue;
                }

                var matches = rule.Matches(expr, context);
                if (!matches && (join is null || !EngineRuleIds.IsListedWithoutSubstitute(rule, expr, join, context)))
                {
                    continue;
                }

                var promise = rule.Promise(expr, context);
                if (promise > 0)
                {
                    listed.Add((EngineRuleIds.ForImplementation(rule, expr, context), promise, matches ? rule : null));
                }
            }

            listed.AddRange(EngineRuleIds.WithoutSubstitute(expr, stage, context, offersEnforcers)
                .Select(static entry => (entry.Id, entry.Promise, (IEngineRule?)null)));
            AddMoves(moves, expr, listed);
            offersEnforcers = false;
        }

        MoveSorter.Sort(moves, static move => (false, move.Promise));
        return moves.SelectMany(static move => move.Rules.Select(rule => (move.Expr, rule))).ToList();
    }

    private static void AddMoves(List<ImplementationMove> moves, EngineGroupExpr expr, List<(int Id, int Promise, IEngineRule? Rule)> listed)
    {
        var lastId = 0;
        ImplementationMove? last = null;
        foreach (var (id, promise, rule) in listed.OrderBy(static entry => entry.Id))
        {
            if (last is null || id != lastId || promise != last.Promise)
            {
                last = new ImplementationMove(expr, promise, []);
                lastId = id;
                moves.Add(last);
            }

            if (rule is not null)
            {
                last.Rules.Add(rule);
            }
        }
    }

    private sealed record ImplementationMove(EngineGroupExpr Expr, int Promise, List<IEngineRule> Rules);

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
        registry.Register(new ProbeFilterScanRule());
        registry.Register(new GetToScanRule());
        registry.Register(new SelectToFilteredIndexSeekRule());
        registry.Register(new SelectToIndexSeekRule());
        registry.Register(new SelectToIndexUnionRule());
        registry.Register(new ProjectToComputeScalarRule());
        registry.Register(new JoinToNestedLoopsRule());
        registry.Register(new JoinToHashJoinRule());
        registry.Register(new ParallelJoinExchangeRule());
        registry.Register(new AdaptiveJoinRule());
        registry.Register(new JoinToMergeJoinRule());
        registry.Register(new LocalGlobalAggregateRule());
        registry.Register(new GroupByToAggregateRule(GroupByAlgorithm.Stream));
        registry.Register(new GroupByToAggregateRule(GroupByAlgorithm.Hash));
        registry.Register(new GroupByToAggregateRule(GroupByAlgorithm.DistinctSort));
        registry.Register(new BatchModeWindowRule());
        registry.Register(new WindowSortElisionRule());
        registry.Register(new SequenceProjectToWindowRule());
        registry.Register(new SpoolToPhysicalSpoolRule());
        registry.Register(new TopOverSortToTopNSortRule());
        registry.Register(new TopToPhysicalTopRule());
        registry.Register(new SortToPhysicalSortRule());
        registry.Register(new UnionAllToConcatRule());
        registry.Register(new PlannedAccessRule());
        registry.Register(new UnionArmsToConcatRule());
        registry.Register(new JoinIdxToHashJoinRule());
        registry.Register(new JoinIdxToMergeJoinRule());
        registry.Register(new SemiJoinToInnerOverDistinctRule());
        registry.Register(new UnionToHashUnionRule());
        registry.Register(new UnionToMergeUnionRule());

        return registry;
    }
}
