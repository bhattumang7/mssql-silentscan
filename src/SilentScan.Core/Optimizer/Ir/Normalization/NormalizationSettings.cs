namespace SilentScan.Core.Optimizer.Ir.Normalization;

public sealed record NormalizationSettings
{
    public bool ParallelDataWarehouse { get; init; }

    public bool CursorFetchUnionStrategy { get; init; }

    public bool RemoteProjectConversion { get; init; }

    public bool ExternalPartitionElimination { get; init; }

    public bool OrderedSpoolRestrictRemap { get; init; }

    public bool OptimizerFixes { get; init; }

    public bool ImpliedNotNullFeature { get; init; }
}
