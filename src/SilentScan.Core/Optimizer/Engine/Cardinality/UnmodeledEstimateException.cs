namespace SilentScan.Core.Optimizer.Engine.Cardinality;

public sealed class UnmodeledEstimateException(string reason) : Exception(reason);
