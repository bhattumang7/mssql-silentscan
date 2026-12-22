namespace SilentScan.Core.Optimizer.Ir;

public abstract class DerivedGroupProperties
{
    public byte DerivedLevels { get; set; }

    public double MinimumRows { get; set; }

    public double MaximumRows { get; set; }

    public abstract int Kind { get; }

    public virtual bool NeedsDerivation(byte level) => (DerivedLevels & level) != level;

    public abstract void PrepareForDerivation();

    public abstract void RecomputeStatistics(double rows);
}

public abstract class GroupPropertyDerivation
{
    private const int TableKind = 1;

    private const byte CardinalityLevel = 2;

    private const double UnsetRows = -1.0;

    private const double RowFloor = 10000.0;

    private const double RowHeadroom = 1.1;

    private const long LargestRowsBits = 0x5FEFFFFFFECD1186;

    public static double LargestRows { get; } = BitConverter.Int64BitsToDouble(LargestRowsBits);

    public static double MaximumFromActual(double actual)
    {
        var threshold = Finite(RowFloor / RowHeadroom);
        return threshold > actual ? RowFloor : Finite(actual * RowHeadroom);
    }

    public static double CappedRows(double rows) => rows > LargestRows ? LargestRows : rows;

    public static void ForceRows(DerivedGroupProperties properties, double actual)
    {
        ArgumentNullException.ThrowIfNull(properties);

        var maximum = MaximumFromActual(actual);
        properties.MaximumRows = maximum > properties.MaximumRows ? maximum : properties.MaximumRows;
        if (properties.MinimumRows > actual)
        {
            properties.MinimumRows = 0.0;
        }

        properties.RecomputeStatistics(CappedRows(actual));
    }

    public void Derive(EngineExpr expr, byte level, bool prepare)
    {
        ArgumentNullException.ThrowIfNull(expr);

        var properties = Properties(expr);
        if (properties is null)
        {
            properties = CreateProperties(expr);
            if (prepare)
            {
                properties.PrepareForDerivation();
            }
        }

        if (!properties.NeedsDerivation(level))
        {
            return;
        }

        foreach (var child in expr.Children)
        {
            Derive(child, level, prepare);
        }

        DeriveOperator(expr, properties, level);
        if (properties.Kind == TableKind && (level & CardinalityLevel) != 0 && ActualRows(expr) is { } actual && actual != UnsetRows)
        {
            ForceRows(properties, actual);
        }
    }

    protected abstract DerivedGroupProperties? Properties(EngineExpr expr);

    protected abstract DerivedGroupProperties CreateProperties(EngineExpr expr);

    protected abstract void DeriveOperator(EngineExpr expr, DerivedGroupProperties properties, byte level);

    protected abstract double? ActualRows(EngineExpr expr);

    private static double Finite(double value)
    {
        if (double.IsNaN(value))
        {
            return 0.0;
        }

        if (value > double.MaxValue)
        {
            return double.MaxValue;
        }

        return value < -double.MaxValue ? -double.MaxValue : value;
    }
}
