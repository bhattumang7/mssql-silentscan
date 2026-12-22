namespace SilentScan.Core.Optimizer.Ir;

public enum HandlerAnswer
{
    ReturnToRaiser = 1,
    NextHandler = 2,
    Raise = 3,
}

public readonly record struct RaisedError(int Class, int State, int Severity, int Argument)
{
    public int Number => (Class * 100) + State;
}

public readonly record struct PrintedError(int Number, int Severity, int Argument);

public sealed class BatchSource
{
    private const byte ModeOwner = 2;

    private const byte ModeFromParent = 0x20;

    private const byte ModeMayInherit = 0x80;

    private const byte JumpToCatchMode = 2;

    private const byte StopMode = 3;

    private const uint PropertyDerivationFlag = 0x400000;

    private const byte NotAutoParameterized = 0x80;

    public byte Flags { get; set; }

    public byte ErrorMode { get; set; }

    public ushort Level { get; set; }

    public BatchSource? Parent { get; set; }

    public ushort State224 { get; set; }

    public uint CompileFlags { get; set; }

    public ushort Kind28 { get; set; }

    public int? CursorKind { get; set; }

    public bool HasResyncObject { get; set; }

    public bool JumpsToCatch()
    {
        if ((Flags & ModeOwner) != 0)
        {
            return ErrorMode == JumpToCatchMode;
        }

        if ((Flags & ModeFromParent) != 0)
        {
            return RequiredParent().ErrorMode == JumpToCatchMode;
        }

        if ((Flags & ModeMayInherit) != 0 && Parent is { } parent && (parent.Flags & ModeOwner) != 0)
        {
            return parent.ErrorMode == JumpToCatchMode;
        }

        return false;
    }

    public bool StopsExecution() => (Flags & ModeOwner) != 0 && ErrorMode == StopMode;

    public bool DerivesProperties() => (Flags & ModeOwner) != 0 && (CompileFlags & PropertyDerivationFlag) != 0;

    public bool IsAutoParameterized()
    {
        if (Parent is not { } parent || Level != parent.Level)
        {
            return false;
        }

        if ((parent.Flags & ModeOwner) == 0 && (parent.Parent is not { } outer || (outer.Flags & ModeOwner) == 0))
        {
            return false;
        }

        return ((State224 >> 8) & NotAutoParameterized) == 0;
    }

    private BatchSource RequiredParent() => Parent ?? throw new InvalidOperationException("The batch source inherits its error mode from a parent it does not have.");
}

public sealed class CompileRepresentation(BatchSource source)
{
    public BatchSource Source { get; } = source;

    public byte BuildFlags { get; set; }

    public byte RetryFlags { get; set; }
}

public sealed class CompileErrorState
{
    public byte Action { get; set; }

    public uint Flags { get; set; }

    public uint InvalidationFlags { get; set; }

    public byte Flag230 { get; set; }

    public byte Flag232 { get; set; }

    public byte Flag24C { get; set; }

    public bool EncryptionInvalidation { get; set; }

    public int? AbortDepth { get; set; }
}

public sealed class FailingStatement
{
    public bool HasStatement { get; set; }

    public ExecutionLevelFacts Deferral { get; set; }

    public int StatementId { get; set; }

    public bool ErrorSinkMarked { get; set; }

    public byte ErrorFlags { get; set; }

    public byte StatementFlags { get; set; }
}

public sealed record HandlerSession
{
    public int TaskMode { get; init; }

    public uint UserOptions { get; init; }

    public bool TransactionAbortOn { get; init; }

    public uint ServerStateFlags { get; init; }

    public bool HasSessionTraceFlags { get; init; }

    public bool SessionTraceFlag3906 { get; init; }

    public bool AnalyticsFrontEnd { get; init; }

    public byte WorkerFlags { get; init; }

    public bool TransactionManagerAborted { get; init; }

    public int CheckDepth { get; init; }

    public bool CheckRemapDisabled { get; init; }

    public bool ConsistencyCheckRunning { get; init; }

    public bool RankedNumberOption { get; init; }

    public bool SubprocessManagerExists { get; init; }

    public int? WorstSubprocessError { get; init; }

    public ushort CurrentDatabaseId { get; init; }

    public ushort? CurrentDatabaseStatus { get; init; }
}

public sealed class HandlerContext
{
    public bool HasExecutionContext { get; init; } = true;

    public bool HasErrorState { get; init; } = true;

    public required CompileRepresentation Representation { get; init; }

    public bool RepresentationActive { get; init; } = true;

    public bool HasStatementObject { get; init; }

    public bool StatementObjectHasTarget { get; init; }

    public required CompileErrorState Errors { get; init; }

    public required HandlerSession Session { get; init; }

    public FailingStatement? CurrentStatement { get; init; }
}

public sealed record CatchSite
{
    public required BatchSource Owner { get; init; }

    public int CompileRequest { get; init; }
}

public sealed record CaughtError
{
    public bool RecompileRequested { get; init; }

    public bool CompileSucceeds { get; init; }

    public bool EndsBatchCompile { get; init; }

    public bool PassedOn { get; init; }

    public bool Rethrown { get; init; }

    public bool? RowsetOption { get; init; }
}

public sealed class HandlerTrace
{
    public List<PrintedError> Printed { get; } = [];

    public bool? PlansInvalidated { get; set; }

    public bool ResetsErrorLine { get; set; }

    public int TaskMarks { get; set; }

    public bool ContainmentChecked { get; set; }

    public bool ProcessExits { get; set; }
}
