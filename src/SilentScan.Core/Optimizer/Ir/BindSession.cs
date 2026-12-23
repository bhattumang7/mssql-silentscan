using SilentScan.Core.Catalog;

namespace SilentScan.Core.Optimizer.Ir;

public sealed partial class BindSession :
    IArithmeticBuildEnvironment,
    IAssignmentEnvironment,
    IComparisonEnvironment,
    IConversionTargetEnvironment,
    IConvertAndFoldEnvironment,
    IConvertTransformEnvironment,
    IExpressionMatchEnvironment,
    IGroupingColumnEnvironment,
    IGroupingEnvironment,
    IMutatorRewriteEnvironment,
    IProjectElementEnvironment,
    IProjectionEnvironment,
    IQueryAlgebrizationEnvironment,
    IRowCountTopEnvironment,
    IScalarTreeEntryEnvironment
{
    public BindSettings Settings { get; init; } = new();

    public BindCatalog Catalog { get; init; } = new();

    public BindCollations Collations { get; init; } = new();

    public bool BindsDefaultConstraint { get; init; }

    public BindErrors Errors { get; init; } = new();

    public LineNumberContext LineContext { get; set; }

    public StatementErrorState CurrentStatementErrors { get; } = new();

    public bool ConsultsEncryptionChange => Settings.ConsultsEncryptionChange;

    public bool HasBindEnvironment => Settings.HasBindEnvironment;

    public bool HasExpression => Settings.HasExpression;

    public bool ExpressionNamesSimpleColumn => Settings.ExpressionNamesSimpleColumn;

    public bool UsesAlternateCollationRule => Settings.UsesAlternateCollationRule;

    public bool UsesCorrectDateTimeConversion => Settings.UsesCorrectDateTimeConversion;

    public bool AnsiPaddingOn => Settings.AnsiPaddingOn;

    public ulong AvailableStackBytes => Settings.AvailableStackBytes;

    public bool QueryRestrictsEncryptedTargets => Settings.QueryRestrictsEncryptedTargets;

    public int DefaultCollationWord => Collations.DatabaseDefaultCollation;

    public bool ExecutionLevelIsNativelyCompiled => Settings.NativelyCompiledModule;

    public bool HasSessionTraceFlags => Settings.SessionTraceFlags.Count > 0;

    public bool ExposesWarehouseFeatures => Settings.WarehouseInstance;

    public bool WarehouseSkipsAutoParameterization => Settings.WarehouseInstance;

    public bool IsWarehouseFrontend => Settings.WarehouseInstance;

    public bool RecompilesMorphedQueries => Settings.WarehouseInstance;

    public bool EncryptionDeductionEnabled => Settings.EncryptionDeductionEnabled;

    public ICatalogAccess OpenReadOnlyMetadata() => Catalog.Access ?? throw Unsupported(nameof(OpenReadOnlyMetadata));

    public static BindSession For(DatabaseCatalog? catalog) => new()
    {
        Settings = BindSettings.From(catalog),
        Catalog = BindCatalog.From(catalog),
        Collations = BindCollations.From(catalog),
    };

    public void Report(EngineError raised) => Errors.Report(raised);

    public void DismissError(int errorNumber) => Errors.Dismiss(errorNumber);

    public bool AreUdtsEquivalent(TypeInfo source, TypeInfo target) => BindCatalog.AreUdtsEquivalent(source, target);

    public bool CollectionsEqual(TypeInfo first, TypeInfo second) => BindCatalog.CollectionsEqual(first, second);

    public int VectorDimensionCapacity(TypeInfo vector) => VectorDimensions.Capacity(vector);

    public int CodePageOfCollation(int collationWord) => Collations.CodePageOfCollation(collationWord);

    public bool CanCollateNonNChar(int collationWord) => Collations.CanCollateNonNChar(collationWord);

    public bool IsCodePageSupported(int codePage) => Collations.IsCodePageSupported(codePage);

    public bool IsLegacyLobTargetEligible(TypeInfo target) => Settings.LegacyLobTargetEligible;

    public bool ConversionDependsOnSourceCollation(TypeInfo source, TypeInfo target) => CastRequirements.ConversionDependsOnSourceCollation(source, target);

    public bool ConvertsWithoutError(TypeInfo source, TypeInfo target) => CastRequirements.ConvertsWithoutError(source, target, this);

    public bool SafeToDiscardForRemote(TypeInfo source, TypeInfo target) =>
        CastRequirements.SafeToDiscardForRemote(source, target, TypeInfoEquality.IsEqualCollation);

    public bool IsNativelyCompiled(QueryBindState query) => Settings.NativelyCompiledModule;

    public bool IsNativelyCompiled(AlgebrizedStatementQuery query) => Settings.NativelyCompiledModule;

    public bool ContainsXmlSchema(XmlSchemaEntry entry) => Catalog.ContainsXmlSchema(entry);

    public void AddXmlSchema(XmlSchemaEntry entry) => Catalog.AddXmlSchema(entry);

    public bool IsSessionTraceOn(uint flag) => Settings.SessionTraceFlags.Contains(checked((int)flag));

    public void SetSessionTrace(uint flag) => Settings.SessionTraceFlags.Add(checked((int)flag));

    public void ClearSessionTrace(uint flag) => Settings.SessionTraceFlags.Remove(checked((int)flag));

    public ConvertOperator CreateConvertOperator(object arena, TypeInfo target, uint flags, int style, uint lineNumber) =>
        new BoundConvert(arena, target, flags, style, lineNumber) { Inserted = true };

    public void NegateConstant(BoundOperator constant) => ((BoundConstant)constant).Negate();

    public bool NeedsConversion(TypeInfo source, TypeInfo target, bool ansiPadding) => ConversionNeed.Needed(source, target, ansiPadding, 0, this);

    private static NotSupportedException Unsupported(string name) => new($"{name} is not supplied by the tool.");
}
