namespace SilentScan.Core.Optimizer.Ir;

public readonly record struct DisallowedOutputError(
    int Number,
    int Severity,
    int State,
    uint LineNumber,
    string? PseudoTable,
    string Name);

public interface IDisallowedOutputErrorSink
{
    void ReportDisallowedOutput(DisallowedOutputError failure);
}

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

    public void Raise(uint lineNumber, IDisallowedOutputErrorSink errors)
    {
        string? pseudoTable = null;
        if (NameOnlyByte == 0)
        {
            pseudoTable = InsertedByte == 0 ? "deleted" : "inserted";
        }

        var number = (MajorNumber * NumberBase) + MinorNumber;
        errors.ReportDisallowedOutput(new DisallowedOutputError(number, ErrorSeverity, ErrorState, lineNumber, pseudoTable, Name));
    }
}
