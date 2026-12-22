using SilentScan.Core.Optimizer.Cardinality;

namespace SilentScan.Core.Optimizer.Costing;

public readonly record struct ChildsRowGoal(double RowsPerOutput, double RowGoal);

public readonly record struct HashJoinProbeRowGoals(double RowsPerOutput, double? ProbeRowGoal);

public readonly record struct CardsWithoutResidual(double A, double B, double C);

public readonly record struct JoinWithoutResidualEstimate(double OutputCard, double LeftAntiCard, double RightAntiCard);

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

    public static int EngineJoinType(JoinKind kind) => kind switch
    {
        JoinKind.Inner => 1,
        JoinKind.LeftSemi => 2,
        JoinKind.RightSemi => 3,
        JoinKind.LeftAntiSemi => 4,
        JoinKind.RightAntiSemi => 5,
        JoinKind.LeftOuter => 6,
        JoinKind.RightOuter => 7,
        JoinKind.FullOuter => 8,
        _ => 0,
    };

    public static CardsWithoutResidual CalcCardWithoutResidualPredicate(
        int engineJoinType,
        double costGoalCard,
        double groupCard,
        int? bitmapExponent,
        JoinWithoutResidualEstimate? withoutResidual)
    {
        if (withoutResidual is { } estimate)
        {
            var output = estimate.OutputCard;
            var leftAnti = estimate.LeftAntiCard;
            var rightAnti = estimate.RightAntiCard;
            if (bitmapExponent is { } exponent)
            {
                var selectivity = CorrelatedExecutionModel.PowHandled(10.0, exponent);
                output = CorrelatedExecutionModel.Handle(selectivity * output);
                leftAnti = CorrelatedExecutionModel.Handle(selectivity * leftAnti);
                rightAnti = CorrelatedExecutionModel.Handle(selectivity * rightAnti);
            }

            var matched = CorrelatedExecutionModel.Handle(CorrelatedExecutionModel.Handle(output - leftAnti) - rightAnti);
            return new CardsWithoutResidual(0.0 > matched ? 0.0 : matched, leftAnti, rightAnti);
        }

        if (engineJoinType is < 1 or > 8)
        {
            return new CardsWithoutResidual(0.0, 0.0, 0.0);
        }

        var card = JoinSelectivityModel.CardForCosting(costGoalCard, groupCard, bitmapExponent);
        return engineJoinType switch
        {
            1 or 2 or 3 => new CardsWithoutResidual(card, 0.0, 0.0),
            4 => new CardsWithoutResidual(0.0, card, 0.0),
            5 => new CardsWithoutResidual(0.0, 0.0, card),
            _ => new CardsWithoutResidual(0.0 > card ? 0.0 : card, 0.0, 0.0),
        };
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
