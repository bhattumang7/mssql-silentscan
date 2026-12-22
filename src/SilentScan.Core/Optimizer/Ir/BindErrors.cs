namespace SilentScan.Core.Optimizer.Ir;

public sealed partial class BindErrors : IEngineErrorSink
{
    private readonly List<EngineError> _raised = [];

    public IReadOnlyList<EngineError> Raised => _raised;

    public void Report(EngineError raised)
    {
        ArgumentNullException.ThrowIfNull(raised);
        _raised.Add(raised);
    }

    public void Dismiss(int number) => _raised.RemoveAll(error => error.Number == number);
}
