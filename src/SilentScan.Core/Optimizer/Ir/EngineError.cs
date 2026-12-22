namespace SilentScan.Core.Optimizer.Ir;

public sealed record EngineError
{
    public EngineError(int number, int? severity = null, int? state = null, params object?[] arguments)
    {
        ArgumentNullException.ThrowIfNull(arguments);
        Number = number;
        Severity = severity;
        State = state;
        Arguments = EquatableList.From<object?>(arguments);
    }

    public int Number { get; }

    public int? Severity { get; }

    public int? State { get; }

    public EquatableList<object?> Arguments { get; }

    public uint? Line { get; init; }
}

public interface IEngineErrorSink
{
    void Report(EngineError raised);
}
