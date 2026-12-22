namespace SilentScan.Core.Optimizer.Ir;

public static class AggregateCallCheck
{
    private const int PercentileCompatibilityLevel = 110;

    private const int ParseSeverity = 15;

    private const int BindSeverity = 16;

    private const int WrongArgumentCount = 174;

    private const int NoOverClause = 10753;

    private const int FrameNotAllowed = 10752;

    private const int NeedsOrder = 4112;

    private const int WithinGroupNotAllowed = 10757;

    private const int OverNotAllowed = 4113;

    private const int WrongSequenceCount = 4114;

    private const int UnrecognizedName = 195;

    private const int NullTreatmentNotAllowed = 16208;

    private const int DefaultFrameNeedsOrder = 10756;

    public static bool IsSequenceFunction(string name) => Upper(name) is "ROW_NUMBER" or "RANK" or "DENSE_RANK" or "NTILE" or "PERCENT_RANK" or "CUME_DIST";

    public static EngineError? Check(string name, AggregateCall call, bool distinct, int compatibilityLevel)
    {
        ArgumentNullException.ThrowIfNull(name);
        ArgumentNullException.ThrowIfNull(call);
        var upper = Upper(name);
        var refusal = IsSequenceFunction(upper) && !distinct ? CheckSequence(upper, call)
            : distinct || call.All ? CheckQuantified(upper, call, distinct)
            : CheckAggregate(upper, call, compatibilityLevel);
        return refusal is { } refused ? new EngineError(refused.Number, SeverityOf(refused.Number), refused.State) : null;
    }

    private static int SeverityOf(int number) =>
        number is NeedsOrder or OverNotAllowed or WrongSequenceCount or 10762 or 16200 ? BindSeverity : ParseSeverity;

    private static string Upper(string name) => name.ToUpperInvariant();

    private static bool AllowsNullTreatment(string name) => name is "LAG" or "LEAD" or "FIRST_VALUE" or "LAST_VALUE";

    private static (int Number, byte State)? Refuse(int number, byte state = 1) => (number, state);

    private static bool IsWindowOnly(string name) =>
        AllowsNullTreatment(name) || name is "PERCENTILE_CONT" or "PERCENTILE_DISC";

    private static (int Number, byte State)? CheckQuantified(string name, AggregateCall call, bool distinct)
    {
        if (IsWindowOnly(name))
        {
            return Refuse(UnrecognizedName, 10);
        }

        if (call.IgnoresNulls is not null)
        {
            return Refuse(NullTreatmentNotAllowed);
        }

        if (!distinct)
        {
            return null;
        }

        if (call.Window is not null)
        {
            return Refuse(10759);
        }

        return name == "APPROX_COUNT_DISTINCT" ? Refuse(16200) : null;
    }

    private static (int Number, byte State)? CheckSequence(string name, AggregateCall call)
    {
        var window = call.Window;
        var expected = name == "NTILE" ? 1 : 0;
        if (window is null)
        {
            return Refuse(NoOverClause, 3);
        }

        if (window.HasFrame)
        {
            return Refuse(FrameNotAllowed, 3);
        }

        if (!window.HasOrder && !window.HasName)
        {
            return Refuse(NeedsOrder);
        }

        if (call.Arguments.Count != expected)
        {
            return Refuse(WrongSequenceCount);
        }

        return call.IgnoresNulls is null ? null : Refuse(NullTreatmentNotAllowed);
    }

    private static (int Number, byte State)? CheckAggregate(string name, AggregateCall call, int compatibilityLevel) => name switch
    {
        "STRING_AGG" => call.Window is not null ? Refuse(OverNotAllowed, 4) : Count(call, 2),
        "FIRST_VALUE" or "LAST_VALUE" => CheckFirstLast(name, call),
        "PERCENTILE_CONT" or "PERCENTILE_DISC" => CheckPercentile(call, compatibilityLevel),
        "LAG" or "LEAD" => CheckLagLead(call),
        "APPROX_COUNT_DISTINCT" => call.WithinGroup is not null ? Refuse(WithinGroupNotAllowed, 3)
            : call.Window is not null ? Refuse(OverNotAllowed, 5)
            : Count(call, 1),
        "APPROX_PERCENTILE_CONT" or "APPROX_PERCENTILE_DISC" => CheckApproximatePercentile(call, compatibilityLevel),
        "JSON_ARRAYAGG" or "JSON_OBJECTAGG" => null,
        _ => CheckOrdinary(call),
    };

    private static (int Number, byte State)? Count(AggregateCall call, int expected) =>
        call.Arguments.Count == expected ? null : Refuse(WrongArgumentCount);

    private static (int Number, byte State)? CheckFirstLast(string name, AggregateCall call)
    {
        if (call.WithinGroup is not null)
        {
            return Refuse(WithinGroupNotAllowed, name == "FIRST_VALUE" ? (byte)7 : (byte)8);
        }

        if (call.Window is not { } window)
        {
            return Refuse(NoOverClause);
        }

        return !window.HasOrder && !window.HasName ? Refuse(NeedsOrder) : Count(call, 1);
    }

    private static (int Number, byte State)? CheckPercentile(AggregateCall call, int compatibilityLevel)
    {
        if (compatibilityLevel < PercentileCompatibilityLevel)
        {
            return Refuse(10762);
        }

        if (call.Arguments.Count != 1)
        {
            return Refuse(WrongArgumentCount);
        }

        if (call.Window is not { } window)
        {
            return Refuse(NoOverClause, 3);
        }

        if (window.HasFrame)
        {
            return Refuse(FrameNotAllowed);
        }

        if (call.WithinGroup is not { } within)
        {
            return Refuse(10754);
        }

        if (window.HasOrder)
        {
            return Refuse(10758);
        }

        if (within.Count != 1)
        {
            return Refuse(10751);
        }

        return call.IgnoresNulls is null ? null : Refuse(NullTreatmentNotAllowed);
    }

    private static (int Number, byte State)? CheckLagLead(AggregateCall call)
    {
        if (call.WithinGroup is not null)
        {
            return Refuse(WithinGroupNotAllowed, 4);
        }

        if (call.Arguments.Count is < 1 or > 3)
        {
            return Refuse(10755);
        }

        if (call.Window is not { } window)
        {
            return Refuse(NoOverClause);
        }

        if (window.HasFrame)
        {
            return Refuse(FrameNotAllowed);
        }

        return !window.HasOrder && !window.HasName ? Refuse(NeedsOrder) : null;
    }

    private static (int Number, byte State)? CheckApproximatePercentile(AggregateCall call, int compatibilityLevel)
    {
        if (compatibilityLevel < PercentileCompatibilityLevel)
        {
            return Refuse(10762);
        }

        if (call.WithinGroup is not { } within)
        {
            return call.Arguments.Count == 3 ? CheckWindowTail(call) : Refuse(10754, 2);
        }

        if (call.Window is not null)
        {
            return Refuse(OverNotAllowed, 8);
        }

        if (call.Arguments.Count != 1)
        {
            return Refuse(WrongArgumentCount, 14);
        }

        return within.Count != 1 ? Refuse(10751, 2) : CheckWindowTail(call);
    }

    private static (int Number, byte State)? CheckOrdinary(AggregateCall call)
    {
        if (call.WithinGroup is not null)
        {
            return Refuse(WithinGroupNotAllowed, 9);
        }

        if (!call.Star && call.Arguments.Count != 1)
        {
            return Refuse(WrongArgumentCount);
        }

        return CheckWindowTail(call);
    }

    private static (int Number, byte State)? CheckWindowTail(AggregateCall call)
    {
        if (call.Window is not null && call.IgnoresNulls is not null)
        {
            return Refuse(NullTreatmentNotAllowed);
        }

        return call.Window is { HasOrder: false, HasName: false, HasFrame: true } ? Refuse(DefaultFrameNeedsOrder) : null;
    }
}
