namespace SilentScan.Core.Optimizer.Costing;

public readonly record struct ChildsRowGoal(double RowsPerOutput, double RowGoal);

public readonly record struct HashJoinProbeRowGoals(double RowsPerOutput, double? ProbeRowGoal);

public readonly record struct CardsWithoutResidual(double A, double B, double C);

public static class RowGoalModel
{
    private const double NoCard = -1.0;

    private const double Card1 = 1.0;

    public static ChildsRowGoal CalculateChildsRowGoal(double childCard, double parentCard, double rowGoal)
    {
        var goal = 0.0;
        if (rowGoal != 0.0 && !(rowGoal > parentCard) && childCard != 0.0 && parentCard != 0.0)
        {
            var scaled = CorrelatedExecutionModel.Handle(rowGoal * CorrelatedExecutionModel.Handle(childCard / parentCard));
            goal = scaled;
            if (Card1 > scaled)
            {
                scaled = Card1;
                goal = Card1;
            }

            if (scaled >= childCard)
            {
                goal = 0.0;
            }
        }

        var rowsPerOutput = 0.0;
        if (childCard != 0.0 && parentCard != 0.0)
        {
            var ratio = CorrelatedExecutionModel.Handle(childCard / parentCard);
            rowsPerOutput = ratio;
            if (Card1 > ratio)
            {
                ratio = Card1;
                rowsPerOutput = Card1;
            }

            if (ratio > childCard)
            {
                rowsPerOutput = 0.0;
            }
        }

        return new ChildsRowGoal(rowsPerOutput, goal);
    }

    public static HashJoinProbeRowGoals CalculateHashJoinProbeRowGoals(
        int engineJoinType,
        double costGoalCard,
        double groupCard,
        int? bitmapExponent,
        double costGoalRows,
        double probeCard,
        CardsWithoutResidual cards,
        double rowsPerOutput)
    {
        var outputCard = costGoalCard != NoCard
            ? costGoalCard
            : JoinSelectivityModel.CardForCosting(NoCard, groupCard, bitmapExponent);

        var matched = CorrelatedExecutionModel.Handle(cards.B + cards.A);
        var needed = CorrelatedExecutionModel.Handle(cards.C + matched);
        var goal = costGoalRows;
        var scale = 1.0;
        var parentCard = outputCard;
        if (needed > outputCard)
        {
            if (outputCard > 0.0)
            {
                scale = CorrelatedExecutionModel.Handle(needed / outputCard);
                goal = CorrelatedExecutionModel.Handle(costGoalRows * scale);
            }

            parentCard = needed;
        }

        double? probeGoal = null;
        switch (engineJoinType)
        {
            case 1 or 3 or 5 or 7:
                {
                    var child = CalculateChildsRowGoal(probeCard, parentCard, goal);
                    rowsPerOutput = child.RowsPerOutput;
                    probeGoal = child.RowGoal;
                    break;
                }

            case 2 or 4:
                probeGoal = 0.0;
                break;

            case 6 or 8:
                {
                    var child = CalculateChildsRowGoal(probeCard, CorrelatedExecutionModel.Handle(cards.C + cards.A), goal);
                    rowsPerOutput = child.RowsPerOutput;
                    probeGoal = child.RowGoal;
                    break;
                }
        }

        return new HashJoinProbeRowGoals(CorrelatedExecutionModel.Handle(scale * rowsPerOutput), probeGoal);
    }
}
