namespace SilentScan.Tests.Architecture;

public sealed class ConversionModelConventionTests
{
    private static readonly string[] TableConsumers =
    [
        Path.Combine("Rules", "ConversionModel.cs"),
        Path.Combine("Rules", "ConversionType.cs"),
        Path.Combine("Rules", "ConversionTables.cs"),
    ];

    private static readonly string[] CollationWordConsumers =
    [
        Path.Combine("Rules", "ConversionModel.cs"),
        Path.Combine("TypeInference", "Collation.cs"),
    ];

    private static string CoreSourceRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "Directory.Build.props")))
        {
            dir = dir.Parent;
        }

        return Path.Combine(dir?.FullName ?? throw new InvalidOperationException("Could not locate repo root from " + AppContext.BaseDirectory), "src", "SilentScan.Core");
    }

    private static readonly string IrDirectory = Path.Combine("Optimizer", "Ir") + Path.DirectorySeparatorChar;

    private static List<string> FilesMentioning(string token, string[] allowed, bool tableLayer = false)
    {
        var root = CoreSourceRoot();
        return
        [
            .. Directory.EnumerateFiles(root, "*.cs", SearchOption.AllDirectories)
                .Select(file => Path.GetRelativePath(root, file))
                .Where(relative => !allowed.Contains(relative) && !(tableLayer && relative.StartsWith(IrDirectory, StringComparison.Ordinal)) && File.ReadAllText(Path.Combine(root, relative)).Contains(token, StringComparison.Ordinal)),
        ];
    }

    [Fact]
    public void OnlyTheConversionModelReadsTheEngineTypeTables() =>
        Assert.Empty(FilesMentioning("ConversionTables.", TableConsumers, tableLayer: true));

    [Fact]
    public void OnlyTheConversionModelDecidesWhetherARecollationKeepsTheSeek() =>
        Assert.Empty(FilesMentioning("KeepsSeekWhenComparedUnder", CollationWordConsumers));

    [Fact]
    public void NoSecondConversionSeekabilityModelExists()
    {
        var superseded = new[] { "TypePairMatrix", "StringConvertSeekability", "IsSeekableThroughConvert", "IsSeekableStringWidening", "IsSeekableRecollation" };

        Assert.Empty(superseded.SelectMany(token => FilesMentioning(token, [])).Distinct());
    }
}
