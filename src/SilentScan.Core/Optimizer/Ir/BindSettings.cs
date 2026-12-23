using SilentScan.Core.Catalog;

namespace SilentScan.Core.Optimizer.Ir;

public sealed partial class BindSettings
{
    public const int DefaultCompatibilityLevel = 170;

    public const int DefaultEngineMajorVersion = 17;

    public const int ExactDateTimeConversionLevel = 130;

    public const ulong WorkerThreadStackBytes = 2048 * 1024;

    private readonly byte? _graphMatchFeatureByte;

    private readonly byte? _graphMatchServerByte;

    private readonly bool? _dataSourceCheckEnabled;

    private readonly bool? _entryCheckEnabled;

    private readonly bool? _serverAllowsWithoutHadoop;

    public int CompatibilityLevel { get; init; } = DefaultCompatibilityLevel;

    public int EngineMajorVersion { get; init; } = DefaultEngineMajorVersion;

    public bool AnsiPaddingOn { get; init; } = true;

    public bool AnsiNullsOn { get; init; } = true;

    public bool FabricDatabase { get; init; }

    public int CatalogCollationType { get; init; }

    public bool ContainedDatabase { get; init; }

    public bool QueryRestrictsEncryptedTargets { get; init; }

    public ulong AvailableStackBytes { get; init; } = WorkerThreadStackBytes;

    public HashSet<int> GlobalTraceFlags { get; init; } = [];

    public HashSet<int> SessionTraceFlags { get; init; } = [];

    public bool WarehouseInstance { get; init; }

    public bool WarehouseBackendSession { get; init; }

    public bool PolarisConfigured { get; init; }

    public bool PolarisServer { get; init; }

    public bool HadoopEnabled { get; init; }

    public bool EncryptionDeductionEnabled { get; init; }

    public bool NativelyCompiledModule { get; init; }

    public bool ConsultsEncryptionChange { get; init; }

    public bool HasBindEnvironment { get; init; }

    public bool HasExpression { get; init; }

    public bool ExpressionNamesSimpleColumn { get; init; }

    public bool UsesAlternateCollationRule { get; init; }

    public bool LegacyLobTargetEligible { get; init; } = true;

    public bool UsesCorrectDateTimeConversion => CompatibilityLevel >= ExactDateTimeConversionLevel;

    public byte GraphMatchFeatureByte
    {
        get => _graphMatchFeatureByte ?? throw Unsupported(nameof(GraphMatchFeatureByte));
        init => _graphMatchFeatureByte = value;
    }

    public byte GraphMatchServerByte
    {
        get => _graphMatchServerByte ?? throw Unsupported(nameof(GraphMatchServerByte));
        init => _graphMatchServerByte = value;
    }

    public bool DataSourceCheckEnabled
    {
        get => _dataSourceCheckEnabled ?? throw Unsupported(nameof(DataSourceCheckEnabled));
        init => _dataSourceCheckEnabled = value;
    }

    public bool EntryCheckEnabled
    {
        get => _entryCheckEnabled ?? throw Unsupported(nameof(EntryCheckEnabled));
        init => _entryCheckEnabled = value;
    }

    public bool ServerAllowsWithoutHadoop
    {
        get => _serverAllowsWithoutHadoop ?? throw Unsupported(nameof(ServerAllowsWithoutHadoop));
        init => _serverAllowsWithoutHadoop = value;
    }

    public bool TraceEnabled(int flag) => GlobalTraceFlags.Contains(flag) || SessionTraceFlags.Contains(flag);

    public static BindSettings From(DatabaseCatalog? catalog) => new()
    {
        CompatibilityLevel = catalog?.CompatibilityLevel ?? (catalog?.EngineMajorVersion * 10) ?? DefaultCompatibilityLevel,
        EngineMajorVersion = catalog?.EngineMajorVersion ?? DefaultEngineMajorVersion,
        CatalogCollationType = catalog?.CatalogCollationType ?? 0,
        ContainedDatabase = catalog?.IsContained ?? false,
        GlobalTraceFlags = [.. catalog?.EnabledGlobalTraceFlags ?? Enumerable.Empty<int>()],
        LedgerDatabase = catalog?.IsLedgerOn ?? (catalog is { IsLedgerEnabled: true } ? true : null),
    };

    private static NotSupportedException Unsupported(string name) => new($"The setting {name} has no known value.");
}
