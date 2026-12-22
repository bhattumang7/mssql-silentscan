namespace SilentScan.Core.Optimizer.Costing;

public readonly record struct JoinCards(double Outer, double Inner, double Output);

public static class JoinSelectivityModel
{
    private const double NoCard = -1.0;

    private const double Card1 = 1.0;

    private const double SelectivityMax = 1.0;

    private const double BitmapExponentBase = 10.0;

    internal static double CardForCosting(double contextCard, double groupCard, int? bitmapExponent)
    {
        if (contextCard != NoCard)
        {
            return contextCard;
        }

        var card = groupCard;
        if (bitmapExponent is { } exponent)
        {
            var factor = CorrelatedExecutionModel.PowHandled(BitmapExponentBase, exponent);
            card = CorrelatedExecutionModel.Handle(card * factor);
        }

        return Card1 > card ? Card1 : card;
    }

    public static JoinCards GetCard(
        double contextCard,
        double groupOuterCard,
        int? bitmapExponent,
        double innerCard,
        double outputCard) =>
        new(CardForCosting(contextCard, groupOuterCard, bitmapExponent), innerCard, outputCard);

    public static double SelJoinSelectivity(
        int engineJoinType,
        double contextCard,
        double groupOuterCard,
        int? bitmapExponent,
        double innerCard,
        double outputCard,
        bool useCardPair)
    {
        var outer = CardForCosting(contextCard, groupOuterCard, bitmapExponent);
        var inner = innerCard;
        if (Card1 > outer && outer > 0.0)
        {
            outer = Card1;
        }

        if (Card1 > inner && inner > 0.0)
        {
            inner = Card1;
        }

        var selectivity = SelectivityMax;
        if (outer != 0.0 && inner != 0.0 && outputCard != 0.0)
        {
            double? divisor = engineJoinType switch
            {
                1 or 7 => useCardPair ? CorrelatedExecutionModel.Handle(outer * inner) : inner,
                2 or 4 => outer,
                3 or 5 => inner,
                6 => useCardPair
                    ? CorrelatedExecutionModel.Handle(outer * inner)
                    : CorrelatedExecutionModel.Handle(inner + CorrelatedExecutionModel.Handle(outer - Card1)),
                8 => FullOuterDivisor(outer, inner, useCardPair),
                _ => null,
            };
            if (divisor is { } by)
            {
                selectivity = CorrelatedExecutionModel.Handle(outputCard / by);
            }
        }

        var capped = SelectivityMax > selectivity ? selectivity : SelectivityMax;
        return capped > 0.0 ? capped : 0.0;
    }

    private static double FullOuterDivisor(double outer, double inner, bool useCardPair)
    {
        if (!useCardPair || outer == Card1 || inner == Card1)
        {
            return CorrelatedExecutionModel.Handle(outer + inner);
        }

        var product = CorrelatedExecutionModel.Handle(outer * inner);
        var sum = CorrelatedExecutionModel.Handle(outer + inner);
        return sum > product ? sum : product;
    }
}
