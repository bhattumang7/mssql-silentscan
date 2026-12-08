using Microsoft.SqlServer.TransactSql.ScriptDom;

namespace SilentScan.Core.Predicates;

internal sealed class PredicateLeafCollector : TSqlFragmentVisitor
{
    private int _notDepth;

    public List<TSqlFragment> Leaves { get; } = [];

    public HashSet<TSqlFragment> NegatedLeaves { get; } = [];

    public override void ExplicitVisit(BooleanNotExpression node)
    {
        _notDepth++;
        base.ExplicitVisit(node);
        _notDepth--;
    }

    public override void ExplicitVisit(BooleanComparisonExpression node)
    {
        Collect(node);
        base.ExplicitVisit(node);
    }

    public override void ExplicitVisit(DistinctPredicate node)
    {
        if (node.IsNot && _notDepth % 2 == 0)
        {
            Collect(new BooleanComparisonExpression
            {
                ComparisonType = BooleanComparisonType.Equals,
                FirstExpression = node.FirstExpression,
                SecondExpression = node.SecondExpression,
                ScriptTokenStream = node.ScriptTokenStream,
                FirstTokenIndex = node.FirstTokenIndex,
                LastTokenIndex = node.LastTokenIndex,
            });
        }

        base.ExplicitVisit(node);
    }

    public override void ExplicitVisit(BooleanTernaryExpression node)
    {
        Collect(node);
        base.ExplicitVisit(node);
    }

    public override void ExplicitVisit(InPredicate node)
    {
        Collect(node);
        base.ExplicitVisit(node);
    }

    public override void ExplicitVisit(LikePredicate node)
    {
        Collect(node);
        base.ExplicitVisit(node);
    }

    public override void ExplicitVisit(RegexpLikePredicate node)
    {
        Collect(node);
        base.ExplicitVisit(node);
    }

    public override void ExplicitVisit(QuerySpecification node)
    {
        _ = node;
    }

    private void Collect(TSqlFragment leaf)
    {
        Leaves.Add(leaf);
        if (_notDepth % 2 == 1)
        {
            NegatedLeaves.Add(leaf);
        }
    }
}
