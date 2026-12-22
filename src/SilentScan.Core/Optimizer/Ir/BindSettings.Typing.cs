namespace SilentScan.Core.Optimizer.Ir;

public sealed partial class BindSettings
{
    public bool OmittedLogBaseAndRoundFunctionGetValues { get; init; } = true;

    public bool ApproximateDistinctChecksComparability { get; init; } = true;

    public bool DateAddTakesBigInteger { get; init; } = true;

    public bool DoublePipeConcatenation { get; init; } = true;

    public bool ComparesVectorsUnderInternalSecurity { get; init; }
}
