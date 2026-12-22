using SilentScan.Core.Optimizer.Cardinality;

namespace SilentScan.Core.Optimizer.Costing;

public sealed record LoopJoinCachedInfo(
    double OutputRows,
    double OuterRows,
    double InnerRows,
    double OuterGoal,
    double InnerGoal,
    double Pairs,
    double InnerRowsUsed,
    double RewindsBeforeFirstRow,
    double RebindsBeforeFirstRow,
    double TotalRewinds,
    double TotalRebinds)
{
    public double OuterRowGoal { get; init; }

    public double InnerRowGoal { get; init; }

    public double RewindsAtGoal { get; init; }

    public double RebindsAtGoal { get; init; }

    public double ContextExecutions { get; init; }

    public double ReferenceExecutions { get; init; }

    public double GoalRewinds { get; init; }

    public double GoalRebinds { get; init; }

    public double RewindsPerOutputRow { get; init; }

    public double RebindsPerOutputRow { get; init; }

    public double Rewinds { get; init; }

    public double Rebinds { get; init; }

    public bool ContextOrdered { get; init; }

    public bool ReferencesOrdered { get; init; }
}

public sealed record LoopJoinCostResult(
    OperatorCost Cost,
    LoopJoinCachedInfo Info);

public static class LoopJoinCostModel
{
    private const double ResidualUnitCost = 0.1 / 1_000_000.0;

    public static double ResidualPredicateUnits(int comparisonConjuncts) =>
        comparisonConjuncts <= 0 ? 0.0 : (3.0 * comparisonConjuncts) + (comparisonConjuncts > 1 ? 1.0 : 0.0);

    public static bool IsSupported(JoinKind kind) =>
        kind is JoinKind.Inner or JoinKind.LeftOuter or JoinKind.LeftSemi or JoinKind.LeftAntiSemi;

    public static LoopJoinCachedInfo? CalcCachedInfo(
        OptCostLines outer,
        OptCostLines inner,
        JoinKind kind,
        double outputRows,
        bool hasPredicate,
        CorrelatedRewindsAndRebinds? correlated = null,
        double rowGoal = 0.0)
    {
        ArgumentNullException.ThrowIfNull(outer);
        ArgumentNullException.ThrowIfNull(inner);
        if (!IsSupported(kind))
        {
            return null;
        }

        var request = new LoopJoinCachedRequest(RowGoalModel.EngineJoinType(kind), outer.Card, inner.Card, outputRows)
        {
            HasPredicate = hasPredicate,
            InnerHasUnboundParameters = correlated is not null,
            Context = new LoopJoinContext { RowGoal = rowGoal },
            References = correlated is { } counts
                ? new LoopJoinReboundReferences([0], counts.Rebinds + 1.0, [], []) { KnownExecutions = counts }
                : null,
        };
        return CalcLoopJoinCachedInfo(request);
    }

    public static LoopJoinCachedInfo CalcLoopJoinCachedInfo(LoopJoinCachedRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        var context = request.Context;
        var outer = JoinSelectivityModel.CardForCosting(context.OuterCard, request.OuterGroupCard, request.OuterBitmapExponent);
        var inner = JoinSelectivityModel.CardForCosting(context.InnerCard, request.InnerGroupCard, request.InnerBitmapExponent);
        var output = JoinSelectivityModel.CardForCosting(context.OutputCard, request.OutputGroupCard, request.OutputBitmapExponent);
        var goals = CalculateGoals(request, outer, inner, output);

        var effectiveOuter = goals.OuterGoal > goals.Pairs ? goals.Pairs : goals.OuterGoal;
        var references = request.References is { Columns.Count: > 0 } bound ? bound : null;
        var ordered = false;
        var referenceExecutions = 0.0;
        double rewinds;
        double rebinds = 0.0;
        double rewindsPerRow;
        double rebindsPerRow = 0.0;
        if (references is not null)
        {
            ordered = references.SkipsOrderCheck || references.IsOrderedByOuter() || request.ApplyOrdersReferences;
            var distinct = references.EstimatedDistinct > outer ? outer : references.EstimatedDistinct;
            distinct = 1.0 > distinct ? 1.0 : distinct;
            referenceExecutions = CorrelatedExecutionModel.Handle(distinct * (context.Executions > 1.0 ? context.Executions : 1.0));
            var counts = references.KnownExecutions ?? CorrelatedExecutionModel.EstimateRebindsAndRewinds(
                goals.Output,
                outer,
                distinct,
                ordered,
                references.Columns.Count == 1 ? references.HistogramRewinds : null);
            rewinds = counts.Rewinds;
            rebinds = counts.Rebinds;
            rewindsPerRow = counts.RewindsPerOutputRow;
            rebindsPerRow = counts.RebindsPerOutputRow;
        }
        else
        {
            rewinds = AtLeastZero(CorrelatedExecutionModel.Handle(outer - 1.0));
            rewindsPerRow = AtLeastZero(CorrelatedExecutionModel.Handle(effectiveOuter - 1.0));
            if (request.InnerHasUnboundParameters)
            {
                ordered = context.Ordered;
                referenceExecutions = context.Executions;
            }
        }

        var (firstRewinds, firstRebinds) = CorrelatedExecutionModel.TotalRewindsAndRebinds(
            request.InnerHasUnboundParameters, context.GoalRewinds, context.GoalRebinds, rewindsPerRow, rebindsPerRow);
        var (totalRewinds, totalRebinds) = CorrelatedExecutionModel.TotalRewindsAndRebinds(
            request.InnerHasUnboundParameters, context.GoalRewinds, context.GoalRebinds, rewinds, rebinds);
        firstRewinds = firstRewinds > totalRewinds ? totalRewinds : firstRewinds;
        firstRebinds = firstRebinds > totalRebinds ? totalRebinds : firstRebinds;

        var outerRowGoal = 0.0;
        var rewindsAtGoal = totalRewinds;
        var rebindsAtGoal = totalRebinds;
        if (!(goals.OuterRowGoal >= outer))
        {
            rewindsAtGoal = ScaleToGoal(firstRewinds, totalRewinds, goals.OuterRowGoal, effectiveOuter, outer);
            rebindsAtGoal = ScaleToGoal(firstRebinds, totalRebinds, goals.OuterRowGoal, effectiveOuter, outer);
            outerRowGoal = context.RowGoal == 0.0 ? 0.0 : goals.OuterRowGoal;
        }

        rewindsAtGoal = rewindsAtGoal > totalRewinds ? totalRewinds : rewindsAtGoal;
        rebindsAtGoal = rebindsAtGoal > totalRebinds ? totalRebinds : rebindsAtGoal;

        var cappedOuter = effectiveOuter > outer ? outer : effectiveOuter;
        cappedOuter = cappedOuter > goals.Pairs ? goals.Pairs : cappedOuter;
        var cappedInner = goals.InnerGoal > inner ? inner : goals.InnerGoal;
        cappedInner = cappedInner > goals.RowsUsed ? goals.RowsUsed : cappedInner;
        cappedInner = cappedInner > goals.Pairs ? goals.Pairs : cappedInner;

        var unbound = request.OuterHasUnboundParameters;
        return new LoopJoinCachedInfo(
            goals.Output,
            outer,
            inner,
            cappedOuter,
            cappedInner,
            goals.Pairs,
            goals.RowsUsed,
            firstRewinds,
            firstRebinds,
            totalRewinds,
            totalRebinds)
        {
            OuterRowGoal = outerRowGoal,
            InnerRowGoal = goals.InnerRowGoal >= inner ? 0.0 : goals.InnerRowGoal,
            RewindsAtGoal = rewindsAtGoal,
            RebindsAtGoal = rebindsAtGoal,
            ContextExecutions = unbound ? context.Executions : 0.0,
            ReferenceExecutions = referenceExecutions,
            GoalRewinds = unbound ? context.GoalRewinds : CorrelatedExecutionModel.Handle(context.GoalRewinds + context.GoalRebinds),
            GoalRebinds = unbound ? context.GoalRebinds : 0.0,
            RewindsPerOutputRow = rewindsPerRow,
            RebindsPerOutputRow = rebindsPerRow,
            Rewinds = rewinds,
            Rebinds = rebinds,
            ContextOrdered = unbound && context.Ordered,
            ReferencesOrdered = ordered,
        };
    }

    private readonly record struct LoopJoinGoals(
        double Output,
        double OuterRowGoal,
        double InnerRowGoal,
        double OuterGoal,
        double InnerGoal,
        double Pairs,
        double RowsUsed);

    private static LoopJoinGoals CalculateGoals(LoopJoinCachedRequest request, double outer, double inner, double output)
    {
        var rowGoal = request.Context.RowGoal;
        var goal = rowGoal == 0.0 || rowGoal > output ? output : rowGoal;
        var joinType = request.EngineJoinType;
        var selectivity = JoinSelectivityModel.SelJoinSelectivity(joinType, outer, outer, null, inner, output, true);
        var cross = CorrelatedExecutionModel.Handle(inner * outer);
        LoopJoinGoals goals;
        if (output == 0.0)
        {
            goals = new LoopJoinGoals(output, outer, inner, outer, inner, cross, inner);
        }
        else
        {
            var ratio = CorrelatedExecutionModel.Handle(output / outer);
            double outerRowGoal;
            double innerRowGoal;
            if (ratio >= goal)
            {
                outerRowGoal = 1.0;
                innerRowGoal = CorrelatedExecutionModel.Handle(inner * CorrelatedExecutionModel.Handle(goal / ratio));
                if (innerRowGoal > 0.0 && 1.0 > innerRowGoal)
                {
                    innerRowGoal = 1.0;
                }
            }
            else
            {
                outerRowGoal = CorrelatedExecutionModel.Handle(goal / ratio);
                innerRowGoal = inner;
            }

            var onePerOuter = outer > 1.0 ? 1.0 : outer;
            var outerGoal = ratio >= 1.0 ? onePerOuter : CorrelatedExecutionModel.Handle(1.0 / ratio);
            var innerGoal = outerGoal > 1.0 ? inner : CorrelatedExecutionModel.Handle(inner / ratio);
            innerGoal = 1.0 > innerGoal ? 1.0 : innerGoal;
            innerGoal = innerGoal > inner ? inner : innerGoal;

            goals = joinType switch
            {
                0 => new LoopJoinGoals(output, 1.0, 1.0, onePerOuter, inner > 1.0 ? 1.0 : inner, cross, inner),
                1 => new LoopJoinGoals(output, outerRowGoal, innerRowGoal, outerGoal, innerGoal, cross, inner),
                2 or 4 => SemiGoals(request, new LoopJoinGoals(output, outerRowGoal, innerRowGoal, outerGoal, innerGoal, 0.0, inner), outer, inner, selectivity),
                6 => new LoopJoinGoals(output, outerRowGoal, innerRowGoal, onePerOuter, innerGoal, cross, inner),
                _ => new LoopJoinGoals(output, outerRowGoal, innerRowGoal, outerGoal, innerGoal, 0.0, inner),
            };
        }

        if ((request.CompatibilityLevel >= 130 || request.DistinctCheckFixEnabled)
            && goals.InnerRowGoal != 0.0
            && request.OuterHasUnboundParameters
            && request.HasPredicate
            && request.InnerKeyDistinct is { } distinct
            && request.Context.Executions > distinct)
        {
            goals = goals with { InnerRowGoal = 0.0 };
        }

        return goals;
    }

    private static LoopJoinGoals SemiGoals(
        LoopJoinCachedRequest request,
        LoopJoinGoals goals,
        double outer,
        double inner,
        double selectivity)
    {
        var semi = request.EngineJoinType == 2;
        var output = goals.Output > outer ? outer : goals.Output;
        var unmatched = CorrelatedExecutionModel.Handle(CorrelatedExecutionModel.Handle(1.0 - selectivity) * outer);
        var fullScans = CorrelatedExecutionModel.Handle(inner * unmatched);
        var half = semi
            ? CorrelatedExecutionModel.Handle((inner >= 2.0 ? inner : 2.0) / 2.0)
            : CorrelatedExecutionModel.Handle(Math.Ceiling(CorrelatedExecutionModel.Handle(inner / 2.0)));
        var matched = CorrelatedExecutionModel.Handle(CorrelatedExecutionModel.Handle(selectivity * outer) * half);
        var pairs = CorrelatedExecutionModel.Handle(fullScans + matched);
        if (request.HasPredicate && !request.IsApply)
        {
            return goals with { Output = output, Pairs = pairs };
        }

        var used = semi ? SemiRowsUsed(output, outer, inner) : AntiRowsUsed(output, outer, inner);
        used = used >= inner ? 0.0 : used;
        return goals with
        {
            Output = output,
            Pairs = outer,
            InnerGoal = inner > 1.0 ? 1.0 : inner,
            InnerRowGoal = used,
            RowsUsed = used,
        };
    }

    private static double SemiRowsUsed(double output, double outer, double inner)
    {
        if (output >= outer)
        {
            return 1.0;
        }

        var missed = CorrelatedExecutionModel.Handle(1.0 - CorrelatedExecutionModel.Handle(output / outer));
        var rows = CorrelatedExecutionModel.Handle(inner * missed);
        return rows > 1.0 ? rows : 1.0;
    }

    private static double AntiRowsUsed(double output, double outer, double inner)
    {
        if (output >= outer)
        {
            return 0.0;
        }

        var rows = CorrelatedExecutionModel.Handle(inner * CorrelatedExecutionModel.Handle(output / outer));
        return rows > 1.0 ? rows : 1.0;
    }

    private static double AtLeastZero(double value) => value > 0.0 ? value : 0.0;

    private static double ScaleToGoal(double minimum, double total, double outerRowGoal, double rowsPerRewind, double outerRows)
    {
        var rounded = CorrelatedExecutionModel.Handle(Math.Ceiling(minimum));
        double ratio;
        double basis;
        if (1.0 < rounded || outerRowGoal <= 1.0)
        {
            ratio = CorrelatedExecutionModel.Handle(outerRowGoal / rowsPerRewind);
            basis = minimum;
        }
        else
        {
            ratio = CorrelatedExecutionModel.Handle(outerRowGoal / outerRows);
            basis = total;
        }

        return CorrelatedExecutionModel.Handle(CorrelatedExecutionModel.Handle(Math.Ceiling(basis)) * ratio);
    }

    public static LoopJoinCostResult? Combine(
        OptCostLines outer,
        OptCostLines inner,
        JoinKind kind,
        double outputRows,
        int comparisonConjuncts,
        double outerMemoryGrantKb = 0.0,
        double innerMemoryGrantKb = 0.0,
        double outerSpillIo = 0.0,
        double innerSpillIo = 0.0,
        double outerSubtreeIo = 0.0,
        double innerSubtreeIo = 0.0,
        CorrelatedRewindsAndRebinds? correlated = null,
        double rowGoal = 0.0)
    {
        var info = CalcCachedInfo(outer, inner, kind, outputRows, comparisonConjuncts > 0, correlated, rowGoal);
        if (info is null)
        {
            return null;
        }

        var residual = ResidualPredicateUnits(comparisonConjuncts) * ResidualUnitCost;
        var outerGoalRows = OptCostLines.RowsAtGoal(outer.Card, info.OuterGoal);
        var innerGoalRows = OptCostLines.RowsAtGoal(inner.Card, info.InnerGoal);
        var innerUsedRows = OptCostLines.RowsAtGoal(inner.Card, info.InnerRowsUsed);
        var outerAll = outer.Card < 1.0 ? 1.0 : outer.Card;

        var localFirst = CostConstants.NestedLoopsCpuPerOuterRow * info.OuterGoal;
        var localLast = CostConstants.NestedLoopsCpuPerOuterRow * info.Pairs;

        double residualFirst;
        if (info.Pairs == info.OuterRows * info.InnerRows)
        {
            residualFirst = residual * info.InnerGoal * info.OuterGoal;
        }
        else
        {
            residualFirst = residual * info.Pairs / (info.OuterRows * info.InnerRows);
        }

        var residualLast = residual * info.Pairs;

        var innerRewindBefore = inner.Rewind(innerUsedRows) * info.RewindsBeforeFirstRow;
        var innerRebindBefore = inner.Rebind(innerUsedRows) * info.RebindsBeforeFirstRow;
        var innerRewindTotal = inner.Rewind(innerUsedRows) * info.TotalRewinds;
        var innerRebindTotal = inner.Rebind(innerUsedRows) * info.TotalRebinds;

        var initialFirst = localFirst + residualFirst + outer.Initial(outerGoalRows) + inner.Initial(innerGoalRows) + innerRewindBefore + innerRebindBefore;
        var initialLast = localLast + residualLast + outer.Initial(outerAll) + inner.Initial(innerUsedRows) + innerRewindTotal + innerRebindTotal;

        var rewindFirst = localFirst + residualFirst + outer.Rewind(outerGoalRows) + inner.Rewind(innerGoalRows) + innerRewindBefore + innerRebindBefore;
        var rewindLast = localLast + residualLast + outer.Rewind(outerAll) + inner.Rewind(innerUsedRows) + innerRewindTotal + innerRebindTotal;

        var rebindFirst = rewindFirst;
        var rebindLast = rewindLast;

        var lines = OptCostLines.FromTotals(
            initialFirst,
            initialLast,
            rewindFirst,
            rewindLast,
            rebindFirst,
            rebindLast,
            info.OutputRows,
            CpuIo.Zero);

        var cost = new OperatorCost(
            0.0,
            localLast,
            lines.InitialAtGoal(rowGoal),
            outerMemoryGrantKb + innerMemoryGrantKb,
            outerSpillIo + innerSpillIo,
            0.0,
            outerSubtreeIo + innerSubtreeIo,
            lines);
        return new LoopJoinCostResult(cost, info);
    }
}
