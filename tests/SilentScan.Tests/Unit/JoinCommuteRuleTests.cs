using SilentScan.Core.Optimizer.Cardinality;
using SilentScan.Core.Optimizer.Costing;
using SilentScan.Core.Optimizer.Engine;
using SilentScan.Core.Optimizer.Engine.Rules;
using SilentScan.Core.Optimizer.Ir;
using Xunit;

namespace SilentScan.Tests.Unit;

public sealed class JoinCommuteRuleTests
{
    [Theory]
    [InlineData(JoinKind.Inner, JoinKind.Inner)]
    [InlineData(JoinKind.LeftOuter, JoinKind.RightOuter)]
    [InlineData(JoinKind.RightOuter, JoinKind.LeftOuter)]
    [InlineData(JoinKind.FullOuter, JoinKind.FullOuter)]
    [InlineData(JoinKind.LeftSemi, JoinKind.RightSemi)]
    [InlineData(JoinKind.RightSemi, JoinKind.LeftSemi)]
    [InlineData(JoinKind.LeftAntiSemi, JoinKind.RightAntiSemi)]
    [InlineData(JoinKind.RightAntiSemi, JoinKind.LeftAntiSemi)]
    public void CommuteSwapsTheInputsAndMirrorsTheKind(JoinKind kind, JoinKind expected)
    {
        var options = CardinalityModelOptions.New(170);
        var memo = new EngineMemo(new ColRefTable());
        var left = new RelConstTableGet(1, EquatableList.Of(new ColRefId(1)));
        var right = new RelConstTableGet(2, EquatableList.Of(new ColRefId(2)));
        var join = new RelJoin(left, right, kind, EquatableList.Of(new JoinColPredicate(new ColRefId(1), new ColRefId(2), ComparisonOperator.LessThan)));
        var context = new EngineRuleContext(
            memo,
            0,
            EngineStages.Search1,
            new SearchSettings(options, CostModelContext.Serial(170)),
            new RequiredProperties(EquatableList<ColRefSortKey>.Empty, false),
            new SearchSwitches(true, true, true, false, false, false),
            (_, _) => null);
        var expression = new EngineGroupExpr(join, EquatableList.Of(3, 4));
        var rule = new JoinCommuteRule();

        Assert.True(rule.Matches(expression, context));
        var substitute = Assert.Single(rule.Apply(expression, context)).LogicalExpr!;
        var swapped = Assert.IsType<RelJoin>(substitute.Op);

        Assert.Equal(expected, swapped.Kind);
        Assert.Same(right, swapped.Left);
        Assert.Same(left, swapped.Right);
        Assert.Equal(EquatableList.Of(4, 3), substitute.ChildGroupIds);
        var predicate = Assert.Single(swapped.Predicates);
        Assert.Equal(new ColRefId(2), predicate.LeftCol);
        Assert.Equal(ComparisonOperator.GreaterThan, predicate.Operator);
    }
}
