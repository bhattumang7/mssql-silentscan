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
        var engineMoves = new List<ImplementationMove>();
        var otherMoves = new List<ImplementationMove>();
        foreach (var expr in expressions.Reverse())
        {
            var join = expr.Op as RelJoin;
            var listed = new List<(int Id, ImplementationMove Move)>();
            foreach (var rule in _rules)
            {
                if (rule.Kind != EngineRuleKind.Implementation || (rule.Stages & stage) == 0)
                {
                    continue;
                }

                var matches = rule.Matches(expr, context);
                if (!matches && (join is null || !EngineRuleIds.IsListedWithoutSubstitute(rule, expr, join, context)))
                {
                    continue;
                }

                var promise = rule.Promise(expr, context);
                if (promise <= 0)
                {
                    continue;
                }

                var move = new ImplementationMove(expr, matches ? rule : null, promise);
                if (join is not null && EngineRuleIds.ForJoin(rule, join) is { } id)
                {
                    listed.Add((id, move));
                }
                else
                {
                    otherMoves.Add(move);
                }
            }

            if (join is not null)
            {
                listed.AddRange(EngineRuleIds.IdxLookups(expr, join, context)
                    .Select(lookup => (lookup.Id, new ImplementationMove(expr, null, lookup.Promise))));
            }

            engineMoves.AddRange(listed.OrderBy(static entry => entry.Id).Select(static entry => entry.Move));
        }

        MoveSorter.Sort(engineMoves, static move => (false, move.Promise));
        return InPromiseOrder(engineMoves, otherMoves.OrderByDescending(static move => move.Promise).ToList());
    }

    private static List<(EngineGroupExpr Expr, IEngineRule Rule)> InPromiseOrder(List<ImplementationMove> first, List<ImplementationMove> second)
    {
        var moves = new List<(EngineGroupExpr Expr, IEngineRule Rule)>(first.Count + second.Count);
        var i = 0;
        var j = 0;
        while (i < first.Count || j < second.Count)
        {
            var move = j >= second.Count || (i < first.Count && first[i].Promise >= second[j].Promise)
                ? first[i++]
                : second[j++];
            if (move.Rule is { } rule)
            {
                moves.Add((move.Expr, rule));
            }
        }

        return moves;
    }

    private readonly record struct ImplementationMove(EngineGroupExpr Expr, IEngineRule? Rule, int Promise);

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
        registry.Register(new JoinToHashJoinRule());
        registry.Register(new ParallelJoinExchangeRule());
        registry.Register(new AdaptiveJoinRule());
        registry.Register(new JoinToMergeJoinRule());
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
