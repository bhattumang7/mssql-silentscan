using SilentScan.Core.Optimizer.Ir;
using SilentScan.Core.TypeInference;

namespace SilentScan.Core.Optimizer.Engine.Rules;

public sealed record IndexStrategyColumnRef(ColRefId Column, byte ValueClass)
{
    public bool OwnedByTable { get; init; } = true;

    public bool HasClassFlag40000 { get; init; }

    public bool ReportsExpression { get; init; }

    public bool IsBaseTableColumn { get; init; }

    public bool IsVirtualColumn { get; init; }

    public bool IsComparableType { get; init; } = true;
}

public sealed record IndexStrategyConvertingArgument(bool PreventsSeek, int ColumnKey, string ExpressionText);

public sealed record IndexStrategyOperand(int OperatorId)
{
    public IndexStrategyColumnRef? Column { get; init; }

    public SqlType? Type { get; init; }

    public IndexStrategyOperand? Source { get; init; }

    public ColRefSet UsedColumns { get; init; }

    public bool IsNullConstant { get; init; }

    public bool IsParameterOrVariable { get; init; }

    public bool StyledConvert { get; init; }

    public bool EnclaveCompareRequired { get; init; }

    public int? IntrinsicId { get; init; }

    public int ConstantNumber { get; init; }

    public int MemberKind { get; init; }

    public bool Implicit { get; init; }
}

public sealed record IndexStrategyComputedMapEntry(ColRefSet UsedColumns, ColRefId Column);

public sealed record IndexStrategyConjunct
{
    public ScalarOp? Source { get; init; }

    public IReadOnlyList<IndexStrategyColumnRef> UsedColumns { get; init; } = [];

    public int OperatorId { get; init; }

    public int? ComparisonType { get; init; }

    public int? LogicalKind { get; init; }

    public int? IntrinsicId { get; init; }

    public IReadOnlyList<IndexStrategyOperand> Values { get; init; } = [];

    public IReadOnlyList<IndexStrategyConjunct> Operands { get; init; } = [];

    public IndexStrategyConjunct? RegexpBounds { get; init; }

    public uint Arity { get; init; } = 2;

    public bool FirstOperandIsNullConstant { get; init; }

    public bool SecondOperandIsNullConstant { get; init; }

    public IReadOnlyList<IndexStrategyColumnRef> NullRejectingColumns { get; init; } = [];

    public IReadOnlyList<IndexStrategyConvertingArgument> Arguments { get; init; } = [];

    public double EstimatedRows { get; init; }
}

public sealed record IndexStrategyRepartitionState(
    IReadOnlyList<int>? IndexSchemeColumnOrdinals,
    int FunctionColumnCount,
    IReadOnlyList<int>? RepartitionColumnOrdinals);

public sealed record IndexStrategyIndexFacts(int IndexId)
{
    public byte TypeBits { get; init; }

    public byte SecondTypeBits { get; init; }

    public int State { get; init; }

    public bool HasPropertyAt370 { get; init; }

    public ColRefSet CoveredColumns { get; init; }

    public IReadOnlyList<ColRefId> KeyColumns { get; init; } = [];

    public bool IsPartitioned { get; init; }

    public bool HasPartitionIdColumn { get; init; }

    public bool StorageAnswersVirtual18 { get; init; } = true;

    public bool StorageAnswersVirtual30 { get; init; } = true;

    public bool HasOnlineBuildState { get; init; }

    public bool Stage2OfBuildingOnline { get; init; }

    public bool PartitionsAlignedWithBase { get; init; } = true;

    public bool IsRepartitioningIndex { get; init; }

    public IndexStrategyRepartitionState? Repartition { get; init; }

    public long Pages { get; init; }

    public bool HasDeltaStore { get; init; }

    public long SegmentPages { get; init; }

    public long DeltaStorePagesAt48 { get; init; }

    public long DeltaStorePagesAt28 { get; init; }

    public bool HasFilter { get; init; }

    public long FilteredRows { get; init; }

    public bool HasPartitionScheme { get; init; }

    public int PartitionSchemeArgument { get; init; }

    public ColRefId? PartitionIdColumn { get; init; }

    public IReadOnlyList<bool> KeyDescending { get; init; } = [];

    public ColRefSet VirtualKeyColumns { get; init; }

    public bool StorageAnswersVirtual8 { get; init; } = true;

    public bool IsColumnstore => (TypeBits & 2) != 0;

    public bool IsClustered => (TypeBits & 4) != 0;

    public bool IsNonclusteredColumnstore => (TypeBits & 6) == 2;
}

public sealed record IndexStrategyComputedExpression(int OperatorId)
{
    public byte TypeId { get; init; }

    public ushort Length { get; init; }

    public IReadOnlyList<IndexStrategyComputedExpression> Arguments { get; init; } = [];

    public bool HasColumnReference { get; init; }

    public bool ColumnReferenceHasDefinition { get; init; }
}

public sealed record IndexStrategyComputedColumn(int Ordinal, byte ValueClass, IndexStrategyComputedExpression Expression);

public sealed record IndexStrategyComputedInput(ColRefId Column, ColRefSet? UsedColumns);

public sealed record IndexStrategyTableFacts
{
    public ColRefSet UnavailableColumns { get; init; }

    public ColRefSet Columns { get; init; }

    public long Pages { get; init; }

    public bool HasForceSeekHint { get; init; }

    public bool HasSeekColumnsHint { get; init; }

    public ColRefSet IndexedColumns { get; init; }

    public ColRefSet SecondIndexedColumns { get; init; }

    public IReadOnlyList<IndexStrategyComputedMapEntry> ComputedColumnMap { get; init; } = [];

    public IReadOnlyList<IndexStrategyComputedInput> ComputedInputs { get; init; } = [];

    public double StatisticsRows { get; init; }

    public double? CardinalityObjectRows { get; init; }

    public IReadOnlyList<IndexStrategyIndexFacts> Indexes { get; init; } = [];

    public IndexStrategyIndexFacts? BaseIndex { get; init; }

    public long Rows { get; init; }

    public byte FlagsD0 { get; init; }

    public byte FlagsD2 { get; init; }

    public byte FlagsD9 { get; init; }

    public bool Repartitioning { get; init; }

    public IReadOnlyList<ColRefId?>? MandatoryColumns { get; init; } = [];

    public ColRefId? BookmarkColumn { get; init; }

    public IReadOnlyList<IndexStrategyComputedColumn>? ComputedColumns { get; init; }

    public IReadOnlySet<int>? CachedComputedColumns { get; init; }

    public bool StorageVirtual70 { get; init; }

    public byte StorageByte2D { get; init; }

    public int DatabaseId { get; init; }

    public int ObjectId { get; init; }
}

public sealed record IndexStrategyTableHints
{
    public ulong Flags { get; init; }

    public float SampleValue { get; init; } = 100f;

    public uint Value1C { get; init; }

    public uint Value30 { get; init; }

    public bool HasValue20 { get; init; }
}

public sealed record IndexStrategyExpression(int OperatorId)
{
    public object? Value70 { get; init; }

    public IReadOnlyList<IndexStrategyExpression> Arguments { get; init; } = [];
}

public sealed record IndexStrategyGetExpression
{
    public IndexStrategyTableHints? Hints { get; init; }

    public IReadOnlyList<int>? ForcedIndexIds { get; init; }

    public byte Flags48 { get; init; }

    public bool NeedsRemap { get; init; }

    public bool RemapSucceeded { get; init; } = true;

    public bool OperatorVirtual1E0 { get; init; }

    public ColRefSet OutputColumns { get; init; }

    public int Arity { get; init; }
}

public sealed record IndexStrategyPlanHintMatch(IReadOnlyList<int> IndexIds, IReadOnlyList<bool> Marked);

public sealed record IndexStrategyRequirements
{
    public IReadOnlyList<IndexStrategyColumnRef> RequiredColumns { get; init; } = [];

    public int RequiredOrderCount { get; init; }

    public bool HasPlanHint { get; init; }

    public bool PlanHintMatchesIndexUnion { get; init; }

    public IndexStrategyPlanHintMatch? IndexIntersectionMatch { get; init; }

    public bool HasDistributionRequirement { get; init; }

    public bool DistributionSatisfied { get; init; }

    public bool SeekMarksRequired { get; init; }
}

public sealed record IndexStrategyInsertTarget(int DatabaseId, int ObjectId)
{
    public bool Columnstore { get; init; }

    public bool ColocatedInsertPlanFound { get; init; }

    public bool ReportsOnlineProperty { get; init; }
}

public sealed record IndexStrategyInsertTargets
{
    public IReadOnlyList<IndexStrategyInsertTarget?> Entries { get; init; } = [];

    public int Value30 { get; init; }

    public byte Flags18 { get; init; }
}

public sealed record IndexStrategySeekWarning(int ColumnKey, string ExpressionText)
{
    public double EstimatedRows { get; set; } = -1.0;

    public double TableRows { get; set; } = -1.0;
}

public sealed record IndexStrategyContext
{
    public Func<int, bool> OptionBit { get; init; } = static _ => false;

    public Func<int, bool> TraceFlag { get; init; } = static _ => false;

    public Func<int, bool> FeatureSwitch { get; init; } = static _ => false;

    public int CompatibilityLevel { get; init; }

    public byte Flags48 { get; init; }

    public uint Flags5C { get; init; }

    public byte Flags63 { get; init; }

    public byte Flags68 { get; init; }

    public byte Flags69 { get; init; }

    public byte Flags6A { get; init; }

    public byte Flags6C { get; init; }

    public byte FlagsB3 { get; init; }

    public byte FlagsB6 { get; init; }

    public bool CorrectConversionSemantics { get; init; }

    public bool KeepsLongDisjunctions { get; init; }

    public bool ConfigurationByte202High { get; init; }

    public bool ConfigurationBit443 { get; init; }

    public bool ConfigurationBit473 { get; init; }

    public bool ForceSortAndRecompute { get; init; }

    public bool ConfigurationByte12BHigh { get; init; }

    public bool ThreadDisallowsPartitionedSeek { get; init; }

    public bool LimitsDisjunctProduct { get; init; }

    public bool SamplingRequiresAlignedPartitions { get; init; }

    public ColRefSet SamplingExcludedColumns { get; init; }

    public IndexStrategyInsertTargets InsertTargets { get; init; } = new();

    public IList<IndexStrategySeekWarning>? SeekWarnings { get; init; }

    public Func<bool, IndexStrategyIndexFacts?, bool> IgnoreNonclusteredColumnstore { get; init; } = static (_, _) => false;
}
