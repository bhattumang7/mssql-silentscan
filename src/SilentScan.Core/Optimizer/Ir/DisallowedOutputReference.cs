namespace SilentScan.Core.Optimizer.Ir;

public sealed class DisallowedOutputReference
{
    private const int NumberBase = 100;

    private const int ErrorSeverity = 16;

    private const int ErrorState = 1;

    public required int MajorNumber { get; init; }

    public required int MinorNumber { get; init; }

    public required string Name { get; init; }

    public byte NameOnlyByte { get; init; }

    public byte InsertedByte { get; init; }

    public void Raise(uint lineNumber, IEngineErrorSink errors)
    {
        string? pseudoTable = null;
        if (NameOnlyByte == 0)
        {
            pseudoTable = InsertedByte == 0 ? "deleted" : "inserted";
        }

        var number = (MajorNumber * NumberBase) + MinorNumber;
        errors.Report(new EngineError(number, ErrorSeverity, ErrorState, pseudoTable, Name) { Line = lineNumber });
    }
}
