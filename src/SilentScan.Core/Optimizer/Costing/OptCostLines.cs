namespace SilentScan.Core.Optimizer.Costing;

public readonly record struct CpuIo(double Cpu, double Io)
{
    public static readonly CpuIo Zero = new(0.0, 0.0);

    public double Total => Io + Cpu;
}

public sealed record ScanCostVectors(
    CpuIo InitialFirstRow,
    CpuIo InitialLastRow,
    CpuIo RewindFirstRow,
    CpuIo RewindLastRow,
    CpuIo RebindFirstRow,
    CpuIo RebindLastRow);

public sealed record OptCostLines(
    double InitialSlope,
    double InitialIntercept,
    double RewindSlope,
    double RewindIntercept,
    double RebindSlope,
    double RebindIntercept,
    double Card,
    CpuIo InitialLastRow,
    double InitialFloor,
    double RewindFloor,
    double RebindFloor)
{
    public ScanCostVectors? Vectors { get; init; }

    public double RowsRead { get; init; }

    public double Pages { get; init; }

    public double PredicateCpu { get; init; }

    public OptCostLines? DisplayedLines { get; init; }

    private const double CardEpsilonDivisor = 1_000_000_000.0;

    public static double RowsAtGoal(double card, double goal)
    {
        var rows = goal == 0.0 || card < goal ? card : goal;
        return rows < 1.0 ? 1.0 : rows;
    }

    public static OptCostLines FromVectors(ScanCostVectors vectors, double card)
    {
        ArgumentNullException.ThrowIfNull(vectors);
        var (initialSlope, initialIntercept, initialFloor) = Line(vectors.InitialFirstRow, vectors.InitialLastRow, card);
        var (rewindSlope, rewindIntercept, rewindFloor) = Line(vectors.RewindFirstRow, vectors.RewindLastRow, card);
        var (rebindSlope, rebindIntercept, rebindFloor) = Line(vectors.RebindFirstRow, vectors.RebindLastRow, card);
        return new OptCostLines(
            initialSlope,
            initialIntercept,
            rewindSlope,
            rewindIntercept,
            rebindSlope,
            rebindIntercept,
            card,
            vectors.InitialLastRow,
            initialFloor,
            rewindFloor,
            rebindFloor)
        {
            Vectors = vectors,
        };
    }

    public OptCostLines? WithCard(double card) =>
        Vectors is null ? null : FromVectors(Vectors, card) with { RowsRead = RowsRead, Pages = Pages, PredicateCpu = PredicateCpu };

    public OptCostLines? WithPredicateCpu(double predicateCpu)
    {
        if (Vectors is null || PredicateCpu != 0.0)
        {
            return null;
        }

        var shifted = new ScanCostVectors(
            Shift(Vectors.InitialFirstRow, predicateCpu),
            Shift(Vectors.InitialLastRow, predicateCpu),
            Shift(Vectors.RewindFirstRow, predicateCpu),
            Shift(Vectors.RewindLastRow, predicateCpu),
            Shift(Vectors.RebindFirstRow, predicateCpu),
            Shift(Vectors.RebindLastRow, predicateCpu));
        return FromVectors(shifted, Card) with { RowsRead = RowsRead, Pages = Pages, PredicateCpu = predicateCpu };
    }

    public OptCostLines RebindsAsRewinds() => this with
    {
        RebindSlope = RewindSlope,
        RebindIntercept = RewindIntercept,
        RebindFloor = RewindFloor,
        Vectors = Vectors is null
            ? null
            : Vectors with { RebindFirstRow = Vectors.RewindFirstRow, RebindLastRow = Vectors.RewindLastRow },
        DisplayedLines = DisplayedLines?.RebindsAsRewinds(),
    };

    public OptCostLines Displayed()
    {
        if (DisplayedLines is not null)
        {
            return DisplayedLines;
        }

        if (Vectors is null || PredicateCpu == 0.0)
        {
            return this;
        }

        var unshifted = new ScanCostVectors(
            Shift(Vectors.InitialFirstRow, -PredicateCpu),
            Shift(Vectors.InitialLastRow, -PredicateCpu),
            Shift(Vectors.RewindFirstRow, -PredicateCpu),
            Shift(Vectors.RewindLastRow, -PredicateCpu),
            Shift(Vectors.RebindFirstRow, -PredicateCpu),
            Shift(Vectors.RebindLastRow, -PredicateCpu));
        return FromVectors(unshifted, Card) with { RowsRead = RowsRead, Pages = Pages };
    }

    private static CpuIo Shift(CpuIo value, double cpu) => new(value.Cpu + cpu, value.Io);

    public static OptCostLines FromTotals(
        double initialFirst,
        double initialLast,
        double rewindFirst,
        double rewindLast,
        double rebindFirst,
        double rebindLast,
        double card,
        CpuIo initialLastRow)
    {
        var (initialSlope, initialIntercept, initialFloor) = LineFromTotals(initialFirst, initialLast, card);
        var (rewindSlope, rewindIntercept, rewindFloor) = LineFromTotals(rewindFirst, rewindLast, card);
        var (rebindSlope, rebindIntercept, rebindFloor) = LineFromTotals(rebindFirst, rebindLast, card);
        return new OptCostLines(
            initialSlope,
            initialIntercept,
            rewindSlope,
            rewindIntercept,
            rebindSlope,
            rebindIntercept,
            card,
            initialLastRow,
            initialFloor,
            rewindFloor,
            rebindFloor);
    }

    public double Initial(double rows) => AtRows(rows, InitialSlope, InitialIntercept, InitialFloor);

    public double Rewind(double rows) => AtRows(rows, RewindSlope, RewindIntercept, RewindFloor);

    public double Rebind(double rows) => AtRows(rows, RebindSlope, RebindIntercept, RebindFloor);

    public double InitialAtGoal(double goal) => Initial(RowsAtGoal(Card, goal));

    public double RewindAtGoal(double goal) => Rewind(RowsAtGoal(Card, goal));

    public double RebindAtGoal(double goal) => Rebind(RowsAtGoal(Card, goal));

    public double TotalToGoal(double goal, double rewinds, double rebinds)
    {
        var rows = RowsAtGoal(Card, goal);
        var rewindPart = BestPlanComparison.Clamp(Rewind(rows) * rewinds);
        var initialPart = Initial(rows);
        var rebindPart = BestPlanComparison.Clamp(Rebind(rows) * rebinds);
        return BestPlanComparison.Clamp(BestPlanComparison.Clamp(rewindPart + initialPart) + rebindPart);
    }

    private static double AtRows(double rows, double slope, double intercept, double floor) =>
        Math.Max(BestPlanComparison.Clamp(BestPlanComparison.Clamp(rows * slope) + intercept), floor);

    private static (double Slope, double Intercept, double Floor) Line(CpuIo first, CpuIo last, double card) =>
        LineFromTotals(first.Io + first.Cpu, last.Io + last.Cpu, card);

    private static (double Slope, double Intercept, double Floor) LineFromTotals(double first, double last, double card)
    {
        var floor = first;
        var firstRow = first <= 0.0 ? 0.0 : first;
        var lastRow = last < firstRow ? firstRow : last;
        if (card <= (1.0 / CardEpsilonDivisor) + 1.0)
        {
            return (0.0, lastRow, floor);
        }

        var slope = (lastRow - firstRow) / (card - 1.0);
        return (slope, firstRow - slope, floor);
    }
}
