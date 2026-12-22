using SilentScan.Core.Catalog;

namespace SilentScan.Core.Optimizer.Ir;

public sealed partial class BindCollations : ICollationHost, ICodePages
{
    public const string DefaultServerCollation = "SQL_Latin1_General_CP1_CI_AS";

    private const int FirstMajorWithUtf8 = 15;

    private const int FirstMajorWithModernJapanese = 14;

    private readonly int? _databaseDefault;

    public string DatabaseCollationName { get; init; } = DefaultServerCollation;

    public int DatabaseDefaultCollation
    {
        get => _databaseDefault
            ?? (CollationWords.TryGet(DatabaseCollationName, out var word)
                ? word
                : throw new NotSupportedException($"The setting {nameof(DatabaseDefaultCollation)} is unknown for {DatabaseCollationName}."));
        init => _databaseDefault = value;
    }

    private readonly int? _catalogDefault;

    public int CatalogDefaultCollation
    {
        get => _catalogDefault ?? throw new NotSupportedException($"The setting {nameof(CatalogDefaultCollation)} is unknown.");
        init => _catalogDefault = value;
    }

    public int EngineMajorVersion { get; init; } = BindSettings.DefaultEngineMajorVersion;

    public bool OperatingSystemCodePagesInstalled { get; init; } = true;

    public bool NonNationalStringsCollate { get; init; } = true;

    public byte Utf8FeatureByte => Flag(EngineMajorVersion >= FirstMajorWithUtf8);

    public byte ModernJapaneseFeatureByte => Flag(EngineMajorVersion >= FirstMajorWithModernJapanese);

    public byte GlobalTraceByte => 0;

    public static BindCollations From(DatabaseCatalog? catalog) => new()
    {
        DatabaseCollationName = catalog?.DefaultCollation?.Name ?? DefaultServerCollation,
        EngineMajorVersion = catalog?.EngineMajorVersion ?? BindSettings.DefaultEngineMajorVersion,
    };

    public int ConvertProbeCharacter(int codePage) => Probe();

    public int TestLeadByte(int codePage, byte value) => Probe();

    public int LastSystemError() => 0;

    public int CodePageOfCollation(int collationWord) => CollationClassification.CodePageOfCollation(collationWord);

    public bool CanCollateNonNChar(int collationWord) => NonNationalStringsCollate;

    public bool IsCodePageSupported(int codePage) => OperatingSystemCodePagesInstalled;

    private static byte Flag(bool value) => value ? (byte)1 : (byte)0;

    private int Probe() => OperatingSystemCodePagesInstalled
        ? 1
        : throw new NotSupportedException($"The setting {nameof(OperatingSystemCodePagesInstalled)} has no known value.");
}
