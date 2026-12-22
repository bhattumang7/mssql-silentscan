namespace SilentScan.Core.Optimizer.Ir;

public sealed class TableSource
{
    public int SourceKind { get; init; }

    public ValueReference? DefaultReference { get; init; }
}

public sealed class TableSourceBinding
{
    public required TableSource Source { get; init; }

    public ValueReference? Reference { get; set; }
}

public abstract class TableMetadata
{
    public byte TableFlags { get; init; }

    public TableSourceBinding? Binding { get; init; }

    public abstract void RebindTableVariable(string name);

    public abstract void AttachSessionObject();

    public abstract void SetExpression(BoundExpression expression);
}

public interface ITableOperator
{
    TableMetadata? Table { get; }
}

public interface ILocatorTableOperator : ITableOperator
{
    bool HasSecondReference { get; }
}

public interface ICursorTableOperator
{
    byte CursorFlags { get; }
}

public abstract class ValueReferenceMap
{
    private const int FirstRestrictedState = 1;

    private const int SecondRestrictedState = 2;

    public const int FirstRestrictedContextError = 413;

    public const int SecondRestrictedContextError = 4129;

    public int State { get; set; }

    public byte Flags { get; set; }

    public object? Reference { get; set; }

    public abstract BoundExpression? NestedSource();

    public abstract ValueReferenceMap CreateNestedMap();

    public abstract ValueReference? MapReference(ValueReference? reference);

    public abstract TableMetadata MapTable(TableMetadata table);

    public abstract void PrepareTableCopy(TableMetadata table, object arena);

    public abstract uint NextReferenceNumber();

    public void RequireUnrestrictedContext(IEngineErrorSink errors)
    {
        if (State == FirstRestrictedState)
        {
            errors.Report(new EngineError(FirstRestrictedContextError));
        }
        else if (State == SecondRestrictedState)
        {
            errors.Report(new EngineError(SecondRestrictedContextError));
        }
    }
}
