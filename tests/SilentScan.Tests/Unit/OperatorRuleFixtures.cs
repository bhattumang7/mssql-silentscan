using SilentScan.Core.Optimizer.Ir;

namespace SilentScan.Tests.Unit;

internal sealed class ConversionFake(int codePage = 1252) : IConversionTargetEnvironment
{
    public bool UsesCorrectDateTimeConversion => true;

    public int DefaultCollationWord => 0x3400d009;

    public bool AnsiPaddingOn => true;

    public bool ConsultsEncryptionChange => false;

    public bool HasBindEnvironment => false;

    public bool HasExpression => false;

    public bool ExpressionNamesSimpleColumn => false;

    public bool CanCollateNonNChar(int collationWord) => true;

    public bool IsCodePageSupported(int codePage) => true;

    public bool IsLegacyLobTargetEligible(TypeInfo target) => true;

    public bool AreUdtsEquivalent(TypeInfo source, TypeInfo target) => false;

    public int VectorDimensionCapacity(TypeInfo vector) => vector.Length;

    public int CodePageOfCollation(int collationWord) => codePage;
}

internal sealed class RuleSettings
{
    public int CodePage { get; set; } = 1252;

    public bool UsesCorrectConversionSemantics { get; set; }

    public bool IsNativeCompiledModule { get; set; }

    public bool ExpressionIsFoldable { get; set; }

    public bool QueryKeepsDateDifferenceConversion { get; set; }

    public bool TaskContextFlagSet { get; set; }

    public bool FileStreamAgentMode { get; set; }

    public bool PhysicalPathTraceEnabled { get; set; }

    public bool FileStreamAvailable { get; set; }

    public (bool HasColumnMarker, uint ColumnCount)? TriggerTarget { get; set; }

    public int CatalogCollationSetting { get; set; }

    public bool CatalogCollationCompareForced { get; set; }

    public bool IsFabricDatabase { get; set; }

    public bool DatabaseCollationMatchesServer { get; set; }

    public int CatalogCollationFromContext { get; set; } = 0x1111;

    public int CatalogCollationBuiltin { get; set; } = 0x29c;

    public bool UnistrCodePageCheckEnabled { get; set; }

    public bool RegexpMaxReplacementEnabled { get; set; }

    public bool RegexpUtf8CollationRewriteEnabled { get; set; }

    public bool JsonContainsPatternToNationalEnabled { get; set; }

    public bool JsonValueReturningEnabled { get; set; }

    public int AggregateKindCode { get; set; }

    public int BytesPerCharacter { get; set; } = 1;

    public bool DominantTypeExists { get; set; } = true;
}

internal sealed class RuleDerivationFake(RuleOperator expression, BindErrors errors, RuleOperand[] operands) : OperatorRuleDerivation(expression, operands, errors)
{
    public RuleDerivationFake(RuleOperator expression, params RuleOperand[] operands)
        : this(expression, new BindErrors(), operands)
    {
    }

    public IReadOnlyList<EngineError> Errors => errors.Raised;

    public RuleSettings Settings { get; set; } = new();

    public AlgTypeInfo[] Operands { get; init; } = [];

    public bool Raise { get; init; } = true;

    public bool AnsiNulls { get; init; } = true;

    public bool AnsiPadding { get; init; } = true;

    public int Compatibility { get; init; } = 160;

    public bool VectorSetting { get; init; }

    public bool CastSucceeds { get; init; } = true;

    public int Question { get; init; }

    public List<int> Casts { get; } = [];

    public List<(int Code, int Score, int Rule)> NoMatches { get; } = [];

    protected override bool AnsiNullsOn => AnsiNulls;

    protected override bool AnsiPaddingOn => AnsiPadding;

    protected override int CompatibilityLevel => Compatibility;

    protected override bool SessionAllowsVectorComparison => VectorSetting;

    protected override int DefaultCollationWord => 0x3400d009;

    protected override IImplicitConversionEnvironment CompileTimeEnvironment => new ConversionFake(Settings.CodePage);

    protected override IConversionTargetEnvironment ConversionEnvironment(int? operandIndex) => new ConversionFake(Settings.CodePage);

    protected override bool AggregateAnswers(int question) => question == Question;

    protected override bool TryCastOperand(int index, AlgTypeInfo target, bool raise)
    {
        Casts.Add(index);
        return CastSucceeds;
    }

    protected override void ReportNoMatch(int bestCode, int bestScore, int bestRule) => NoMatches.Add((bestCode, bestScore, bestRule));

    protected override bool UsesCorrectConversionSemantics => Settings.UsesCorrectConversionSemantics;

    protected override bool IsNativeCompiledModule => Settings.IsNativeCompiledModule;

    protected override bool ExpressionIsFoldable => Settings.ExpressionIsFoldable;

    protected override bool QueryKeepsDateDifferenceConversion => Settings.QueryKeepsDateDifferenceConversion;

    protected override bool TaskContextFlagSet => Settings.TaskContextFlagSet;

    protected override bool FileStreamAgentMode => Settings.FileStreamAgentMode;

    protected override bool PhysicalPathTraceEnabled => Settings.PhysicalPathTraceEnabled;

    protected override bool FileStreamAvailable => Settings.FileStreamAvailable;

    protected override int CatalogCollationSetting => Settings.CatalogCollationSetting;

    protected override bool CatalogCollationCompareForced => Settings.CatalogCollationCompareForced;

    protected override bool IsFabricDatabase => Settings.IsFabricDatabase;

    protected override bool DatabaseCollationMatchesServer => Settings.DatabaseCollationMatchesServer;

    protected override int CatalogCollationFromContext => Settings.CatalogCollationFromContext;

    protected override bool UnistrCodePageCheckEnabled => Settings.UnistrCodePageCheckEnabled;

    protected override bool RegexpMaxReplacementEnabled => Settings.RegexpMaxReplacementEnabled;

    protected override bool RegexpUtf8CollationRewriteEnabled => Settings.RegexpUtf8CollationRewriteEnabled;

    protected override bool JsonContainsPatternToNationalEnabled => Settings.JsonContainsPatternToNationalEnabled;

    protected override bool JsonValueReturningEnabled => Settings.JsonValueReturningEnabled;

    protected override int AggregateKindCode => Settings.AggregateKindCode;

    protected override (bool HasColumnMarker, uint ColumnCount)? TriggerTarget => Settings.TriggerTarget;

    protected override int CatalogCollationBuiltin
    {
        get => Settings.CatalogCollationBuiltin;
        set => Settings.CatalogCollationBuiltin = value;
    }

    protected override int MaxBytesPerCharacter(int collationWord) => Settings.BytesPerCharacter;

    protected override TypeInfo SystemType(int userTypeId) => new(TdsTypeCode.UserDefined, 1, (ushort)userTypeId, 0, 0, 0);

    protected override bool DominantTypeExists(IReadOnlyList<AlgTypeInfo> candidates, bool raise) => Settings.DominantTypeExists;
}
