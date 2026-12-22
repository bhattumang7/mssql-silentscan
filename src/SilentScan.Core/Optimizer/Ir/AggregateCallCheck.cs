namespace SilentScan.Core.Optimizer.Ir;

public static class AggregateCallCheck
{
    private const int PercentileCompatibilityLevel = 110;

    private const int Severity = 16;

    private const byte State = 1;

    private const int WrongArgumentCount = 174;

    private const int NoOverClause = 10753;

    private const int FrameNotAllowed = 10752;

    private const int NeedsOrder = 4112;

    private const int WithinGroupNotAllowed = 10757;

    private const int OverNotAllowed = 4113;

    public static bool IsSequenceFunction(string name) => Upper(name) is "ROW_NUMBER" or "RANK" or "DENSE_RANK" or "NTILE" or "PERCENT_RANK" or "CUME_DIST";

    public static EngineError? Check(string name, AggregateCall call, bool distinct, int compatibilityLevel)
    {
        ArgumentNullException.ThrowIfNull(name);
        ArgumentNullException.ThrowIfNull(call);
        var upper = Upper(name);
        var number = distinct ? CheckDistinct(upper, call)
            : IsSequenceFunction(upper) ? CheckSequence(upper, call)
            : CheckAggregate(upper, call, compatibilityLevel);
        return number is { } refused ? new EngineError(refused, Severity, State) : null;
    }

    private static string Upper(string name) => name.ToUpperInvariant();

    private static bool AllowsNullTreatment(string name) => name is "LAG" or "LEAD" or "FIRST_VALUE" or "LAST_VALUE";

    private static int? CheckDistinct(string name, AggregateCall call)
    {
        if (call.IgnoresNulls is not null && !AllowsNullTreatment(name))
        {
            return 16208;
        }

        if (call.Window is not null)
        {
            return 10759;
        }

        return name == "APPROX_COUNT_DISTINCT" ? 16200 : null;
    }

    private static int? CheckSequence(string name, AggregateCall call)
    {
        var window = call.Window;
        var expected = name == "NTILE" ? 1 : 0;
        if (window is null)
        {
            return NoOverClause;
        }

        if (window.HasFrame)
        {
            return FrameNotAllowed;
        }

        if (!window.HasOrder && !window.HasName)
        {
            return NeedsOrder;
        }

        if (call.Arguments.Count < expected)
        {
            return WrongArgumentCount;
        }

        if (call.Arguments.Count > expected)
        {
            return 4114;
        }

        return call.IgnoresNulls is null ? null : 16208;
    }

    private static int? CheckAggregate(string name, AggregateCall call, int compatibilityLevel) => name switch
    {
        "STRING_AGG" => call.Window is not null ? OverNotAllowed : Count(call, 2),
        "FIRST_VALUE" or "LAST_VALUE" => CheckFirstLast(call),
        "PERCENTILE_CONT" or "PERCENTILE_DISC" => CheckPercentile(call, compatibilityLevel),
        "LAG" or "LEAD" => CheckLagLead(call),
        "APPROX_COUNT_DISTINCT" => call.WithinGroup is not null ? WithinGroupNotAllowed
            : call.Window is not null ? OverNotAllowed
            : Count(call, 1),
        "APPROX_PERCENTILE_CONT" or "APPROX_PERCENTILE_DISC" => CheckApproximatePercentile(call, compatibilityLevel),
        "JSON_ARRAYAGG" or "JSON_OBJECTAGG" => null,
        _ => CheckOrdinary(call),
    };

    private static int? Count(AggregateCall call, int expected) =>
        call.Arguments.Count == expected ? null : WrongArgumentCount;

    private static int? CheckFirstLast(AggregateCall call)
    {
        if (call.WithinGroup is not null)
        {
            return WithinGroupNotAllowed;
        }

        if (call.Window is not { } window)
        {
            return NoOverClause;
        }

        return !window.HasOrder && !window.HasName ? NeedsOrder : Count(call, 1);
    }

    private static int? CheckPercentile(AggregateCall call, int compatibilityLevel)
    {
        if (compatibilityLevel < PercentileCompatibilityLevel)
        {
            return 10762;
        }

        if (call.Arguments.Count != 1)
        {
            return WrongArgumentCount;
        }

        if (call.Window is not { } window)
        {
            return NoOverClause;
        }

        if (window.HasFrame)
        {
            return FrameNotAllowed;
        }

        if (call.WithinGroup is not { } within)
        {
            return 10754;
        }

        if (window.HasOrder)
        {
            return 10758;
        }

        if (within.Count != 1)
        {
            return 10751;
        }

        return call.IgnoresNulls is null ? null : 16208;
    }

    private static int? CheckLagLead(AggregateCall call)
    {
        if (call.WithinGroup is not null)
        {
            return WithinGroupNotAllowed;
        }

        if (call.Arguments.Count is < 1 or > 3)
        {
            return 10755;
        }

        if (call.Window is not { } window)
        {
            return NoOverClause;
        }

        if (window.HasFrame)
        {
            return FrameNotAllowed;
        }

        return !window.HasOrder && !window.HasName ? NeedsOrder : null;
    }

    private static int? CheckApproximatePercentile(AggregateCall call, int compatibilityLevel)
    {
        if (compatibilityLevel < PercentileCompatibilityLevel)
        {
            return 10762;
        }

        if (call.WithinGroup is not { } within)
        {
            return 10754;
        }

        if (call.Window is not null)
        {
            return OverNotAllowed;
        }

        if (call.Arguments.Count != 1)
        {
            return WrongArgumentCount;
        }

        return within.Count != 1 ? 10751 : null;
    }

    private static int? CheckOrdinary(AggregateCall call)
    {
        if (call.WithinGroup is not null)
        {
            return WithinGroupNotAllowed;
        }

        if (!call.Star && call.Arguments.Count != 1)
        {
            return WrongArgumentCount;
        }

        if (call.Window is not null && call.IgnoresNulls is not null)
        {
            return 16208;
        }

        return call.Window is { HasOrder: false, HasName: false, HasFrame: true } ? 10756 : null;
    }
}
