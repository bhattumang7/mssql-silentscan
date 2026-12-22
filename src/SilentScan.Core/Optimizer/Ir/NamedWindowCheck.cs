namespace SilentScan.Core.Optimizer.Ir;

public sealed record WindowClauses(bool Partition, bool Order, bool Frame);

public sealed record WindowDefinitionShape(string Name, string? Base, WindowClauses Clauses);

public sealed record NamedWindow(EngineError? DefinitionError, WindowClauses? Definition, WindowClauses Written, bool HasWindowClause);

public static class NamedWindowCheck
{
    private const int Severity = 15;

    private const int FrameNotAllowed = 4106;

    private const int SpecifiedTwice = 4123;

    private const int UndefinedName = 5362;

    private const int PercentileWithOrder = 5363;

    private const int FrameWithoutOrder = 5364;

    private const int CircularReference = 5365;

    private const int OrderRequired = 5366;

    private const int ClauseInBothDefinitions = 5367;

    public static (EngineError? Error, IReadOnlyDictionary<string, WindowClauses> Resolved) Resolve(
        IReadOnlyList<WindowDefinitionShape> definitions)
    {
        ArgumentNullException.ThrowIfNull(definitions);
        var byName = new Dictionary<string, WindowDefinitionShape>(StringComparer.OrdinalIgnoreCase);
        foreach (var definition in definitions)
        {
            byName.TryAdd(definition.Name, definition);
        }

        var resolved = new Dictionary<string, WindowClauses>(StringComparer.OrdinalIgnoreCase);
        foreach (var definition in definitions)
        {
            var clauses = definition.Clauses;
            var visited = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { definition.Name };
            var name = definition.Base;
            while (name is not null)
            {
                if (!byName.TryGetValue(name, out var referenced))
                {
                    return (Refused(UndefinedName, 7), resolved);
                }

                visited.Add(referenced.Name);
                if (referenced.Base is { } next && visited.Contains(next))
                {
                    return (Refused(CircularReference, 1), resolved);
                }

                if (Repeats(referenced.Clauses, clauses) || (referenced.Clauses.Frame && clauses.Frame))
                {
                    return (Refused(ClauseInBothDefinitions, 2), resolved);
                }

                clauses = new WindowClauses(
                    clauses.Partition || referenced.Clauses.Partition,
                    clauses.Order || referenced.Clauses.Order,
                    clauses.Frame || referenced.Clauses.Frame);
                name = referenced.Base;
            }

            resolved.TryAdd(definition.Name, clauses);
        }

        return (null, resolved);
    }

    public static EngineError? CheckSequence(NamedWindow window)
    {
        ArgumentNullException.ThrowIfNull(window);
        if (window.DefinitionError is { } broken)
        {
            return broken;
        }

        if (window.Definition is not { } definition)
        {
            return Refused(UndefinedName, window.HasWindowClause ? (byte)6 : (byte)5);
        }

        if (Repeats(definition, window.Written))
        {
            return Refused(SpecifiedTwice, 3);
        }

        if (definition.Frame)
        {
            return Refused(FrameNotAllowed, 2);
        }

        return definition.Order || window.Written.Order ? null : Refused(OrderRequired, 3);
    }

    public static EngineError? CheckAggregate(int kind, NamedWindow window)
    {
        ArgumentNullException.ThrowIfNull(window);
        if (window.DefinitionError is { } broken)
        {
            return broken;
        }

        if (window.Definition is not { } definition)
        {
            return Refused(UndefinedName, window.HasWindowClause ? (byte)4 : (byte)3);
        }

        var percentile = kind is AggregateKinds.PercentileContinuous or AggregateKinds.PercentileDiscrete;
        if (percentile && definition.Order)
        {
            return Refused(PercentileWithOrder, 1);
        }

        if (Repeats(definition, window.Written) || (definition.Frame && window.Written.Frame))
        {
            return Refused(SpecifiedTwice, 2);
        }

        if (definition.Frame && (percentile || kind is AggregateKinds.Lag or AggregateKinds.Lead))
        {
            return Refused(FrameNotAllowed, 1);
        }

        var ordered = definition.Order || window.Written.Order;
        if (kind is AggregateKinds.Lag or AggregateKinds.Lead or AggregateKinds.FirstValue or AggregateKinds.LastValue)
        {
            return ordered ? null : Refused(OrderRequired, 2);
        }

        return !ordered && (definition.Frame || window.Written.Frame) ? Refused(FrameWithoutOrder, 1) : null;
    }

    private static bool Repeats(WindowClauses first, WindowClauses second) =>
        (first.Order && second.Order) || (first.Partition && second.Partition);

    private static EngineError Refused(int number, byte state) => new(number, Severity, state);
}
