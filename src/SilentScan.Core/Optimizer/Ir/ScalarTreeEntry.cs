namespace SilentScan.Core.Optimizer.Ir;

public interface IScopeStampTarget
{
    void Stamp(object? scope);
}

public interface IScalarTreeEntryEnvironment : IEngineErrorSink
{
    ulong AvailableStackBytes { get; }

    object? CurrentScope { get; }

    BoundExpression BindOperator(BoundExpression expr, int mode);

    bool StampsFirstInput(BoundOperator op);

    IScopeStampTarget? FirstInput(BoundOperator op);
}

public static class ScalarTreeEntry
{
    private const ulong RequiredStackBytes = 0x34e20;

    public static BoundExpression Bind(BoundExpression expr, int mode, IScalarTreeEntryEnvironment environment)
    {
        ArgumentNullException.ThrowIfNull(expr);
        ArgumentNullException.ThrowIfNull(environment);
        if (environment.AvailableStackBytes < RequiredStackBytes)
        {
            environment.ReportError(ExpressionCopier.StackExhaustedError);
        }

        var bound = environment.BindOperator(expr, mode);
        if (environment.StampsFirstInput(expr.Operator))
        {
            environment.FirstInput(expr.Operator)?.Stamp(environment.CurrentScope);
        }

        return bound;
    }
}
