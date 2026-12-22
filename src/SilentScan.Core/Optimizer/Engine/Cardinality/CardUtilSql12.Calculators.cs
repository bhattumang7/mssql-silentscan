namespace SilentScan.Core.Optimizer.Engine.Cardinality;

internal interface ISelectivityCalculator
{
    bool TryCalculate(out double probability);

    ISelectivityCalculator? Fallback(out bool retry);
}

internal sealed class FixedSelectivityCalculator(double selectivity) : ISelectivityCalculator
{
    public bool TryCalculate(out double probability)
    {
        probability = selectivity;
        return true;
    }

    public ISelectivityCalculator? Fallback(out bool retry)
    {
        retry = false;
        return this;
    }
}

internal readonly record struct SelectivityResult(double Probability, ISelectivityCalculator? Calculator);

internal readonly record struct JoinSourceDescriptor(int Kind, int FirstId, int SecondId);

internal static partial class CardUtilSql12
{
    private const double MaximumProbability = 1.0;

    public static SelectivityResult ProbCalculateFilter(
        Func<ISelectivityCalculator> planFilter,
        bool ignoredForAncestors,
        bool fixedFilterContextFlag)
    {
        var calculator = planFilter();
        if (ignoredForAncestors && fixedFilterContextFlag)
        {
            calculator = new FixedSelectivityCalculator(MaximumProbability);
        }

        return ProbCalculate(calculator);
    }

    public static SelectivityResult ProbCalculateJoin(
        JoinSourceDescriptor? left,
        JoinSourceDescriptor? right,
        Func<ISelectivityCalculator?> guessEquality,
        Func<ISelectivityCalculator?> planSemiOrSimple,
        Func<ISelectivityCalculator> planPredicate)
    {
        ISelectivityCalculator? calculator = null;
        if (left is { Kind: 0 } first && right is { Kind: 0 } second
            && first.FirstId == second.FirstId && first.SecondId == second.SecondId)
        {
            calculator = guessEquality();
        }

        calculator ??= planSemiOrSimple() ?? planPredicate();
        return ProbCalculate(calculator);
    }

    private static SelectivityResult ProbCalculate(ISelectivityCalculator calculator)
    {
        var current = calculator;
        while (true)
        {
            if (current.TryCalculate(out var probability))
            {
                return new SelectivityResult(probability, current);
            }

            var next = current.Fallback(out var retry);
            if (!retry)
            {
                return new SelectivityResult(0.0, null);
            }

            current = next!;
        }
    }
}
