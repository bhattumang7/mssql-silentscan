using SilentScan.Core.Predicates;
using SilentScan.Tests.Support;

namespace SilentScan.Tests.Predicates;

[Trait("Category", "Oracle")]
public sealed class IntegerAverageConvertedToFractionEngineAgreementTests : OracleTestFixture
{
    private const string RuleId = "silentscan/write-loss/integer-average-converted-to-fraction";

    private sealed record AverageCase(string Name, string Argument, string Wrap, bool EngineDiffers, bool Flagged, string Distinct = "", string Over = "");

    private static readonly AverageCase[] Cases =
    [
        new("IntToDecimal", "i", "CAST({0} AS DECIMAL(10, 2))", true, true),
        new("BigIntToFloat", "bi", "CAST({0} AS FLOAT)", true, true),
        new("SmallIntToMoney", "si", "CONVERT(MONEY, {0})", true, true),
        new("TinyIntToNumeric", "ti", "CAST({0} AS NUMERIC(8, 3))", true, true),
        new("IntToReal", "i", "CAST({0} AS REAL)", true, true),
        new("DistinctInt", "i", "CAST({0} AS DECIMAL(10, 2))", true, true, Distinct: "DISTINCT "),
        new("WindowedInt", "i", "CAST({0} AS DECIMAL(10, 2))", true, true, Over: " OVER ()"),
        new("IntegerExpression", "i * 2", "CAST({0} AS DECIMAL(10, 2))", true, true),
        new("FloatColumn", "f", "CAST({0} AS DECIMAL(10, 2))", false, false),
        new("DecimalColumn", "d", "CAST({0} AS DECIMAL(10, 2))", false, false),
        new("DecimalExpression", "i * 1.0", "CAST({0} AS DECIMAL(10, 2))", false, false),
        new("IntegerTarget", "i", "CAST({0} AS INT)", false, false),
        new("ScaleZeroTarget", "i", "CAST({0} AS DECIMAL(10, 0))", true, false),
        new("DefaultScaleTarget", "i", "CAST({0} AS DECIMAL(10))", true, false),
        new("TextTarget", "i", "CAST({0} AS VARCHAR(10))", true, false),
    ];

    private static readonly Lazy<Task<HashSet<string>>> FlaggedProcedures = new(FlaggedProceduresAsync);

    public static TheoryData<string> CaseNames() => [.. Cases.Select(c => c.Name)];

    protected override string Ddl => FullDdl;

    private static string FullDdl => SchemaDdl + string.Concat(Cases.Select(ProcedureDdl));

    private static string SchemaDdl => """
        CREATE TABLE dbo.T (ti TINYINT NOT NULL, si SMALLINT NOT NULL, i INT NOT NULL, bi BIGINT NOT NULL, d DECIMAL(10, 2) NOT NULL, f FLOAT NOT NULL);
        GO
        INSERT INTO dbo.T (ti, si, i, bi, d, f) VALUES (1, 1, 1, 1, 1, 1), (2, 2, 2, 2, 2, 2), (2, 2, 2, 2, 2, 2);
        GO

        """;

    private static string Written(AverageCase c) =>
        $"SELECT {string.Format(System.Globalization.CultureInfo.InvariantCulture, c.Wrap, $"AVG({c.Distinct}{c.Argument}){c.Over}")} AS V FROM dbo.T";

    private static string Corrected(AverageCase c) =>
        $"SELECT {string.Format(System.Globalization.CultureInfo.InvariantCulture, c.Wrap, $"AVG({c.Distinct}CAST({c.Argument} AS DECIMAL(38, 6))){c.Over}")} AS V FROM dbo.T";

    private static string ProcedureDdl(AverageCase c) => $"CREATE PROCEDURE dbo.P_{c.Name} AS BEGIN\n{Written(c)};\nEND;\nGO\n";

    private static async Task<HashSet<string>> FlaggedProceduresAsync()
    {
        var report = await EngineAuthoritativeScan.ScanAsync(FullDdl);
        return [.. report.FindingsByRuleId.Values.SelectMany(findings => findings).OfType<ControlFlowRiskFinding>().Where(f => f.RuleId == RuleId).Select(f => f.ModuleQualifiedName)];
    }

    private static string Values(IEnumerable<object?[]> rows) =>
        string.Join("|", rows.Select(row => Convert.ToString(row[0], System.Globalization.CultureInfo.InvariantCulture)));

    [Theory]
    [MemberData(nameof(CaseNames))]
    public async Task ScannerReportsTheConversionExactlyWhereTheEngineAveragesAnIntegerBeforeConvertingIt(string name)
    {
        var match = Cases.Single(c => c.Name == name);

        var asWritten = Values(await RowsAsync($"EXEC dbo.P_{name};"));
        var withFraction = Values(await RowsAsync(Corrected(match)));
        var flagged = (await FlaggedProcedures.Value).Contains($"dbo.P_{name}");

        Assert.Equal(match.EngineDiffers, asWritten != withFraction);
        Assert.Equal(match.Flagged, flagged);
    }
}
