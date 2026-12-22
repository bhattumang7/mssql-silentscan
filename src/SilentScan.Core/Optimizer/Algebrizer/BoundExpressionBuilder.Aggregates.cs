using SilentScan.Core.Optimizer.Ir;

namespace SilentScan.Core.Optimizer.Algebrizer;

public sealed partial class BoundExpressionBuilder
{
    private const int ColumnInTileCount = 4195;

    private const string PartitionClause = "PARTITION BY";

    private readonly List<ClauseExpression> _clauses = [];

    private bool _admitsSystemClr;

    public IReadOnlyList<ClauseExpression> Clauses => _clauses;

    private BoundExpression BuildAggregate(ScaAggFunc aggregate)
    {
        var name = aggregate.AggregateName.ToUpperInvariant();
        if (aggregate.Call is not { } call)
        {
            return BuildSingleArgumentAggregate(name, aggregate);
        }

        if (AggregateCallCheck.Check(name, call, aggregate.IsDistinct, session.Settings.CompatibilityLevel) is { } refused)
        {
            return Refuse(refused);
        }

        if (call.Window?.Named is { } named && CheckNamedWindow(name, call, named) is { } broken)
        {
            return Refuse(broken);
        }

        if (name == "NTILE" && call.Arguments.Any(argument => !argument.UsedColRefs().IsEmpty))
        {
            return Refuse(new EngineError(ColumnInTileCount, 15, 1));
        }

        var built = AggregateCallCheck.IsSequenceFunction(name)
            ? BuildSequenceFunction(name, call)
            : BuildCheckedAggregate(name, aggregate.IsDistinct, call);
        AddClauses(name, call);
        return built;
    }

    private static EngineError? CheckNamedWindow(string name, AggregateCall call, NamedWindow window)
    {
        if (AggregateCallCheck.IsSequenceFunction(name))
        {
            return NamedWindowCheck.CheckSequence(window);
        }

        return AggregateKinds.Of(name) is { } kind
            ? NamedWindowCheck.CheckAggregate(call.IgnoresNulls == true ? kind + 1 : kind, window)
            : window.DefinitionError;
    }

    private BoundExpression BuildSingleArgumentAggregate(string name, ScaAggFunc aggregate)
    {
        var kind = AggregateKinds.Of(name);
        if (kind is null or AggregateKinds.StringAggregate)
        {
            throw new NotSupportedException($"arguments of aggregate {name} are not kept by {nameof(ScaAggFunc)}");
        }

        var argument = aggregate.Argument is null ? IntArgument(0) : Build(aggregate.Argument);
        return new BoundExpression(new BoundAggregate(derivation.Arena, kind.Value, aggregate.IsDistinct), argument);
    }

    private BoundExpression Refuse(EngineError refused)
    {
        session.Report(refused);
        return UntypedNull();
    }

    private BoundExpression IntArgument(int value) => BuiltinArguments.IntConstant(derivation.Arena, value);

    private BoundExpression BuildSequenceFunction(string name, AggregateCall call)
    {
        var function = name switch
        {
            "ROW_NUMBER" => SequenceFunction.RowNumber,
            "RANK" => SequenceFunction.Rank,
            "DENSE_RANK" => SequenceFunction.DenseRank,
            "NTILE" => SequenceFunction.Tile,
            "PERCENT_RANK" => SequenceFunction.PercentRank,
            _ => SequenceFunction.CumulativeDistribution,
        };
        return new BoundExpression(new BoundSequenceFunction(derivation.Arena, function), [.. call.Arguments.Select(Build)]);
    }

    private BoundExpression BuildCheckedAggregate(string name, bool distinct, AggregateCall call)
    {
        var kind = AggregateKinds.Of(name) ?? throw new NotSupportedException($"aggregate {name}");
        if (call.IgnoresNulls == true)
        {
            kind++;
        }

        var takesSystemClr = (!distinct && kind is AggregateKinds.Min or AggregateKinds.Max) || kind is AggregateKinds.Count or AggregateKinds.CountBig
            or (>= AggregateKinds.LastValue and <= AggregateKinds.FirstValue + 1);
        BoundExpression[] arguments = [.. call.Arguments.Select(argument => takesSystemClr ? BuildColumnOfAnyType(argument) : Build(argument))];
        arguments = kind switch
        {
            AggregateKinds.PercentileContinuous or AggregateKinds.PercentileDiscrete => [.. arguments, Build(call.WithinGroup![0])],
            AggregateKinds.ApproximatePercentileContinuous or AggregateKinds.ApproximatePercentileDiscrete when call.WithinGroup is not null =>
                [.. arguments, Build(call.WithinGroup![0]), IntArgument(call.WithinGroupDescending ? 1 : 0)],
            AggregateKinds.JsonArrayAggregate or AggregateKinds.JsonObjectAggregate => [.. arguments, IntArgument(0), IntArgument(0)],
            _ when arguments.Length == 0 => [IntArgument(0)],
            _ => arguments,
        };
        var built = new BoundAggregate(derivation.Arena, kind, distinct)
        {
            Grouped = call.Window is null,
            ReturnsJson = call.ReturnsJson,
        };
        return new BoundExpression(built, arguments);
    }

    private BoundExpression BuildColumnOfAnyType(ScalarOp argument)
    {
        _admitsSystemClr = argument is ScaColRef;
        try
        {
            return Build(argument);
        }
        finally
        {
            _admitsSystemClr = false;
        }
    }

    private void AddClauses(string name, AggregateCall call)
    {
        if (name is "APPROX_PERCENTILE_CONT" or "APPROX_PERCENTILE_DISC")
        {
            _clauses.AddRange((call.WithinGroup ?? EquatableList<ScalarOp>.Empty).Select(order => new ClauseExpression(Build(order), false, true)));
        }

        if (name is "STRING_AGG" or "JSON_ARRAYAGG" or "JSON_OBJECTAGG" && call.WithinGroup is { } ordered)
        {
            _clauses.AddRange(ordered.Select(order => new ClauseExpression(BuildColumnOfAnyType(order), true, true)));
        }

        if (call.Window is not { } window)
        {
            return;
        }

        _clauses.AddRange(window.Partitions.Select(partition => new ClauseExpression(BuildColumnOfAnyType(partition), true, false)));
        var ordering = name is "PERCENTILE_CONT" or "PERCENTILE_DISC" ? call.WithinGroup! : window.Order;
        _clauses.AddRange(ordering.Select(order => new ClauseExpression(BuildColumnOfAnyType(order), true, true)));
    }
}
