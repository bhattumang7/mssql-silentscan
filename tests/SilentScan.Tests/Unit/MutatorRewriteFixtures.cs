using SilentScan.Core.Optimizer.Ir;

namespace SilentScan.Tests.Unit;

internal sealed class RewriteEnvironment : IMutatorRewriteEnvironment
{
    public List<int> Errors { get; } = [];

    public List<string> Log { get; } = [];

    public ulong AvailableStackBytes { get; set; } = 0x100000;

    public LineNumberContext LineContext { get; set; }

    public int QueryClassNo { get; set; } = 0xf8;

    public bool NeedsStep { get; set; }

    public bool AnsiPaddingOn => true;

    public bool QueryRestrictsEncryptedTargets => false;

    public bool LargeLiteralOptionOn => false;

    public bool RemoteFlagOn => false;

    public bool DependsOnCollation { get; set; }

    public bool Needs { get; set; } = true;

    public bool ConsultsEncryptionChange => false;

    public bool HasBindEnvironment => true;

    public bool HasExpression => false;

    public bool ExpressionNamesSimpleColumn => false;

    public CastInsertion? LastPlan { get; private set; }

    public bool AreUdtsEquivalent(TypeInfo source, TypeInfo target) => false;

    public int VectorDimensionCapacity(TypeInfo vector) => 0;

    public int CodePageOfCollation(int collationWord) => CollationClassification.CodePageOfCollation(collationWord);

    public bool CanCollateNonNChar(int collationWord) => true;

    public bool IsCodePageSupported(int codePage) => true;

    public bool IsLegacyLobTargetEligible(TypeInfo target) => true;

    public bool ConversionDependsOnSourceCollation(TypeInfo source, TypeInfo target) => DependsOnCollation;

    public bool NeedsConversion(TypeInfo source, TypeInfo target, bool ansiPadding) => Needs;

    public bool ConvertsWithoutError(TypeInfo source, TypeInfo target) => true;

    public bool SafeToDiscardForRemote(TypeInfo source, TypeInfo target) => false;

    public bool UdtNeedsTwoSteps(TypeInfo source, TypeInfo target) => false;

    public void Report(EngineError raised)
    {
        if (raised.Arguments is [var operatorText])
        {
            Log.Add($"compound {raised.Number} {operatorText} {raised.Line}");
        }
        else
        {
            Errors.Add(raised.Number);
        }
    }

    public BoundExpression BuildConversion(BoundExpression source, CastInsertion plan)
    {
        LastPlan = plan;
        return new BoundExpression(new StubOperator(plan.Target), source);
    }

    public BoundExpression BuildArithmetic(object arena, BoundExpression target, BoundExpression source, int arithmeticOperator, int lineNumber)
    {
        Log.Add($"arithmetic {arithmeticOperator} {lineNumber}");
        return new BoundExpression(new StubOperator(source.Operator.Type), target, source);
    }

    public string ComposeName(IReadOnlyList<string> parts) => string.Join('.', parts);

    public void InitializeRemoteReference(RemoteTableValueReference copy) => Log.Add("init");

    public void ApplyRemoteColumnType(RemoteTableValueReference copy, RemoteTableValueReference source) => Log.Add("type");

    public void SetDerivedTableName(RemoteTableValueReference copy, string name) => Log.Add($"derived {name}");

    public bool RemoteSourceNeedsExtraStep(RemoteTableValueReference source) => NeedsStep;

    public void ApplyRemoteExtraStep(RemoteTableValueReference copy) => Log.Add("extra");
}

internal sealed class StubOperator : BoundOperator
{
    private readonly int _classNo;

    public StubOperator(TypeInfo type, int classNo = 1, object? arena = null)
        : base(arena ?? new object(), type, 1, 0) => _classNo = classNo;

    public override int ClassNo => _classNo;

    public TableMetadata? Table { get; init; }

    public override BoundOperator Copy(object arena, ValueReferenceMap? map, ICopyEnvironment environment) =>
        new StubOperator(Type, _classNo, arena);

    public override void AfterCopy(BoundExpression node)
    {
    }
}
