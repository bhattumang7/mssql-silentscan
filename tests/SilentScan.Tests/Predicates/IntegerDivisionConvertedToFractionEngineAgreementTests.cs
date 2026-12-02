using SilentScan.Core.Predicates;
using SilentScan.Tests.Support;

namespace SilentScan.Tests.Predicates;

[Trait("Category", "Oracle")]
public sealed class IntegerDivisionConvertedToFractionEngineAgreementTests : OracleTestFixture
{
    private const string RuleId = "silentscan/write-loss/integer-division-converted-to-fraction";

    private sealed record DivisionCase(string Name, string Written, string Fixed, bool EngineDiffers, bool Flagged);

    private static readonly DivisionCase[] Cases =
    [
        new("IntByInt", "CAST(a / b AS DECIMAL(9, 2))", "CAST(CAST(a AS DECIMAL(38, 6)) / b AS DECIMAL(9, 2))", true, true),
        new("PercentageWithDecimalFactor", "CAST(a / b * 100.0 AS DECIMAL(9, 2))", "CAST(CAST(a AS DECIMAL(38, 6)) / b * 100.0 AS DECIMAL(9, 2))", true, true),
        new("DivisionInParentheses", "CAST((a / b) * 1.0 AS DECIMAL(9, 2))", "CAST((CAST(a AS DECIMAL(38, 6)) / b) * 1.0 AS DECIMAL(9, 2))", true, true),
        new("BigIntByInt", "CAST(bi / b AS FLOAT)", "CAST(CAST(bi AS DECIMAL(38, 6)) / b AS FLOAT)", true, true),
        new("ConvertFunction", "CONVERT(DECIMAL(9, 2), a / b)", "CONVERT(DECIMAL(9, 2), CAST(a AS DECIMAL(38, 6)) / b)", true, true),
        new("ColumnByLiteral", "CAST(a / 2 AS DECIMAL(9, 2))", "CAST(CAST(a AS DECIMAL(38, 6)) / 2 AS DECIMAL(9, 2))", true, true),
        new("MoneyTarget", "CAST(a / b AS MONEY)", "CAST(CAST(a AS DECIMAL(38, 6)) / b AS MONEY)", true, true),
        new("SubtractedFromDecimal", "CAST(10.5 - a / b AS DECIMAL(9, 2))", "CAST(10.5 - CAST(a AS DECIMAL(38, 6)) / b AS DECIMAL(9, 2))", true, true),
        new("DecimalNumerator", "CAST(a * 1.0 / b AS DECIMAL(9, 2))", "CAST(a * 1.0 / b AS DECIMAL(9, 2))", false, false),
        new("DecimalColumnNumerator", "CAST(d / b AS DECIMAL(9, 2))", "CAST(d / b AS DECIMAL(9, 2))", false, false),
        new("FloatColumnNumerator", "CAST(f / b AS DECIMAL(9, 2))", "CAST(f / b AS DECIMAL(9, 2))", false, false),
        new("IntegerTarget", "CAST(a / b AS INT)", "CAST(CAST(a AS DECIMAL(38, 6)) / b AS INT)", false, false),
        new("ScaleZeroTarget", "CAST(a / b AS DECIMAL(9, 0))", "CAST(CAST(a AS DECIMAL(38, 6)) / b AS DECIMAL(9, 0))", true, false),
        new("LiteralsOnly", "CAST(10 / 4 AS DECIMAL(9, 2))", "CAST(CAST(10 AS DECIMAL(38, 6)) / 4 AS DECIMAL(9, 2))", true, false),
        new("ThroughFunction", "CAST(ABS(a / b) AS DECIMAL(9, 2))", "CAST(ABS(CAST(a AS DECIMAL(38, 6)) / b) AS DECIMAL(9, 2))", true, false),
        new("NoConversion", "a / b", "CAST(a AS DECIMAL(38, 6)) / b", true, false),
        new("Modulo", "CAST(a % b AS DECIMAL(9, 2))", "CAST(a % b AS DECIMAL(9, 2))", false, false),
    ];

    private static readonly Lazy<Task<HashSet<string>>> FlaggedProcedures = new(FlaggedProceduresAsync);

    public static TheoryData<string> CaseNames() => [.. Cases.Select(c => c.Name)];

    protected override string Ddl => FullDdl;

    private static string FullDdl => SchemaDdl + string.Concat(Cases.Select(ProcedureDdl));

    private static string SchemaDdl => """
        CREATE TABLE dbo.T (a INT NOT NULL, b INT NOT NULL, bi BIGINT NOT NULL, d DECIMAL(10, 2) NOT NULL, f FLOAT NOT NULL);
        GO
        INSERT INTO dbo.T (a, b, bi, d, f) VALUES (7, 2, 7, 7, 7), (1, 3, 1, 1, 1);
        GO

        """;

    private static string ProcedureDdl(DivisionCase c) => $"CREATE PROCEDURE dbo.P_{c.Name} AS BEGIN\nSELECT {c.Written} AS V FROM dbo.T ORDER BY a;\nEND;\nGO\n";

    private static async Task<HashSet<string>> FlaggedProceduresAsync()
    {
        var report = await EngineAuthoritativeScan.ScanAsync(FullDdl);
        return [.. report.FindingsByRuleId.Values.SelectMany(findings => findings).OfType<ControlFlowRiskFinding>().Where(f => f.RuleId == RuleId).Select(f => f.ModuleQualifiedName)];
    }

    private static string Values(IEnumerable<object?[]> rows) =>
        string.Join("|", rows.Select(row => Convert.ToString(row[0], System.Globalization.CultureInfo.InvariantCulture)));

    [Theory]
    [MemberData(nameof(CaseNames))]
    public async Task ScannerReportsTheConversionExactlyWhereTheEngineDividesIntegersBeforeConvertingTheQuotient(string name)
    {
        var match = Cases.Single(c => c.Name == name);

        var asWritten = Values(await RowsAsync($"EXEC dbo.P_{name};"));
        var withFraction = Values(await RowsAsync($"SELECT {match.Fixed} AS V FROM dbo.T ORDER BY a;"));
        var flagged = (await FlaggedProcedures.Value).Contains($"dbo.P_{name}");

        Assert.Equal(match.EngineDiffers, asWritten != withFraction);
        Assert.Equal(match.Flagged, flagged);
    }
}
