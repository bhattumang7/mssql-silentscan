using SilentScan.Core.Optimizer.Ir;

namespace SilentScan.Core.Optimizer.Algebrizer;

public sealed partial class BoundExpressionBuilder
{
    private const int ColumnInTileCount = 4195;

    private const string PartitionClause = "PARTITION BY";

    private readonly List<ClauseExpression> _clauses = [];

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

        BoundExpression[] arguments = [.. call.Arguments.Select(Build)];
        arguments = kind switch
        {
            AggregateKinds.PercentileContinuous or AggregateKinds.PercentileDiscrete => [.. arguments, Build(call.WithinGroup![0])],
            AggregateKinds.ApproximatePercentileContinuous or AggregateKinds.ApproximatePercentileDiscrete =>
                [.. arguments, Build(call.WithinGroup![0]), IntArgument(call.WithinGroupDescending ? 1 : 0)],
            AggregateKinds.JsonArrayAggregate or AggregateKinds.JsonObjectAggregate => [.. arguments, IntArgument(0), IntArgument(0)],
            _ when arguments.Length == 0 => [IntArgument(0)],
            _ => arguments,
        };
        return new BoundExpression(new BoundAggregate(derivation.Arena, kind, distinct), arguments);
    }

    private void AddClauses(string name, AggregateCall call)
    {
        if (name is "APPROX_PERCENTILE_CONT" or "APPROX_PERCENTILE_DISC")
        {
            _clauses.AddRange(call.WithinGroup!.Select(order => new ClauseExpression(Build(order), false, true)));
        }

        if (call.Window is not { } window)
        {
            return;
        }

        _clauses.AddRange(window.Partitions.Select(partition => new ClauseExpression(Build(partition), true, false)));
        var ordering = name is "PERCENTILE_CONT" or "PERCENTILE_DISC" ? call.WithinGroup! : window.Order;
        _clauses.AddRange(ordering.Select(order => new ClauseExpression(Build(order), true, true)));
    }
}
