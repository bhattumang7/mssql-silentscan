using SilentScan.Core.Predicates;
using SilentScan.Tests.Support;

namespace SilentScan.Tests.Predicates;

[Trait("Category", "Oracle")]
public sealed class OrderByAliasEngineAgreementTests : OracleTestFixture
{
    private const string RuleId = "silentscan/correctness/order-by-name-binds-to-converted-alias";

    private sealed record OrderCase(string Name, string Select, string OrderBy, string Reference, bool EngineDiffers, bool Flagged, string Top = "", string Distinct = "");

    private static readonly OrderCase[] Cases =
    [
        new("DateStyle103", "CONVERT(varchar(10), d, 103) AS d", "d", "t.d", true, true),
        new("DateStyle103Parenthesized", "CONVERT(varchar(10), d, 103) AS d", "(d)", "t.d", true, true),
        new("DateStyle103OtherCase", "CONVERT(varchar(10), d, 103) AS d", "D", "t.d", true, true),
        new("DateStyle103Descending", "CONVERT(varchar(10), d, 103) AS d", "d DESC", "t.d DESC", true, true),
        new("DateStyle101TopOne", "CONVERT(varchar(10), d, 101) AS d", "d DESC", "t.d DESC", true, true, Top: "TOP (1) "),
        new("DateStyle0", "CONVERT(varchar(20), d, 0) AS d", "d", "t.d", true, true),
        new("DateTimeCastWithoutStyle", "CAST(dt AS varchar(30)) AS dt", "dt", "t.dt", true, true),
        new("DateTimeConvertWithoutStyle", "CONVERT(nvarchar(30), dt) AS dt", "dt", "t.dt", true, true),
        new("SmallDateTimeCastWithoutStyle", "CAST(sdt AS varchar(30)) AS sdt", "sdt", "t.sdt", true, true),
        new("DateTime2Style106", "CONVERT(varchar(20), d2, 106) AS d2", "d2", "t.d2", true, true),
        new("DateTimeOffsetStyle105", "CONVERT(varchar(20), dto, 105) AS dto", "dto", "t.dto", true, true),
        new("TimeStyle100", "CONVERT(varchar(20), ti, 100) AS ti", "ti", "t.ti", true, true),
        new("AliasWithoutAs", "CONVERT(varchar(10), d, 103) d", "d", "t.d", true, true),
        new("FormatDayFirst", "FORMAT(d, 'dd/MM/yyyy') AS d", "d", "t.d", true, true),
        new("FormatMonthFirst", "FORMAT(d, 'MM-dd-yyyy') AS d", "d", "t.d", true, true),
        new("QualifiedSourceInsideConvert", "CONVERT(varchar(10), t.d, 103) AS d", "d", "t.d", true, true),
        new("IsoStyle23", "CONVERT(varchar(10), d, 23) AS d", "d", "t.d", false, false),
        new("IsoStyle120", "CONVERT(varchar(19), dt, 120) AS dt", "dt", "t.dt", false, false),
        new("IsoStyle112", "CONVERT(varchar(8), d, 112) AS d", "d", "t.d", false, false),
        new("DateCastWithoutStyleIsIso", "CAST(d AS varchar(10)) AS d", "d", "t.d", false, false),
        new("DateTime2CastWithoutStyleIsIso", "CAST(d2 AS varchar(30)) AS d2", "d2", "t.d2", false, false),
        new("FormatYearFirst", "FORMAT(d, 'yyyy-MM-dd') AS d", "d", "t.d", false, false),
        new("QualifiedOrderBy", "CONVERT(varchar(10), d, 103) AS d", "t.d", "t.d", false, false),
        new("OrderByExpression", "CONVERT(varchar(10), d, 103) AS d", "CAST(d AS date)", "t.d", false, false),
        new("AliasDiffersFromColumn", "CONVERT(varchar(10), d, 103) AS ds", "ds", "t.d", true, false),
        new("TimeOnlyStyle108", "CONVERT(varchar(8), dt, 108) AS dt", "dt", "t.dt", true, false),
        new("StyleFromVariable", "CONVERT(varchar(10), d, @Style) AS d", "d", "t.d", true, false),
        new("IntegerCastToVarchar", "CAST(n AS varchar(10)) AS n", "n", "t.n", true, true),
        new("IntegerConvertToNVarchar", "CONVERT(nvarchar(10), n) AS n", "n", "t.n", true, true),
        new("DecimalCastToVarchar", "CAST(x AS varchar(20)) AS x", "x", "t.x", true, true),
        new("NegatedIntegerCastToVarchar", "CAST(-n AS varchar(10)) AS n", "n", "t.n", true, true),
        new("Negation", "-n AS n", "n", "t.n", true, true),
        new("NegationDescending", "-n AS n", "n DESC", "t.n DESC", true, true),
        new("NegationParenthesized", "(-(n)) AS n", "n", "t.n", true, true),
        new("NegationQualifiedSource", "-t.n AS n", "n", "t.n", true, true),
        new("SubtractedFromConstant", "100 - n AS n", "n", "t.n", true, true),
        new("MultipliedByNegativeConstant", "n * -3 AS n", "n", "t.n", true, true),
        new("NegativeConstantMultipliesColumn", "-3 * n AS n", "n", "t.n", true, true),
        new("DividedByNegativeConstant", "x / -2 AS x", "x", "t.x", true, true),
        new("NegatedDecimal", "-x AS x", "x", "t.x", true, true),
        new("MultipliedByZero", "n * 0 AS n, Id", "n", "t.n", true, true),
        new("AddedConstant", "n + 1 AS n", "n", "t.n", false, false),
        new("SubtractedConstant", "n - 1 AS n", "n", "t.n", false, false),
        new("MultipliedByPositiveConstant", "n * 2 AS n", "n", "t.n", false, false),
        new("DividedByPositiveConstant", "x / 2 AS x", "x", "t.x", false, false),
        new("DoubleNegation", "-(-n) AS n", "n", "t.n", false, false),
        new("UnaryPlus", "+n AS n", "n", "t.n", false, false),
        new("WidenedToBigint", "CAST(n AS bigint) AS n", "n", "t.n", false, false),
        new("WidenedToDecimal", "CAST(n AS decimal(12, 2)) AS n", "n", "t.n", false, false),
        new("NegatedThenWidened", "CAST(-n AS bigint) AS n", "n", "t.n", true, true),
        new("BitCastToVarchar", "CAST(b AS varchar(1)) AS b", "b", "t.b", false, false),
        new("NegationWithQualifiedOrderBy", "-n AS n", "t.n", "t.n", false, false),
        new("NegationWithDifferentAlias", "-n AS neg", "neg", "t.n", true, false),
        new("NegationWithDistinct", "-n AS n", "n", "t.n", true, false, Distinct: "DISTINCT "),
        new("SumOfTwoColumns", "n + Id AS n", "n", "t.n", false, false),
        new("ColumnPlusVariable", "n + @Style AS n", "n", "t.n", false, false),
        new("AbsoluteValue", "ABS(n) AS n", "n", "t.n", false, false),
        new("ColumnItself", "d AS d", "d", "t.d", false, false),
        new("DistinctSelect", "CONVERT(varchar(10), d, 103) AS d", "d", "t.d", true, false, Distinct: "DISTINCT "),
    ];

    private static readonly Lazy<Task<HashSet<string>>> FlaggedProcedures = new(FlaggedProceduresAsync);

    public static TheoryData<string> CaseNames() => [.. Cases.Select(c => c.Name)];

    protected override string Ddl => FullDdl;

    private static string FullDdl => SchemaDdl + string.Concat(Cases.Select(ProcedureDdl));

    private static string SchemaDdl => """
        CREATE TABLE dbo.T (Id INT NOT NULL, n INT NOT NULL, d DATE NOT NULL, dt DATETIME NOT NULL, sdt SMALLDATETIME NOT NULL, d2 DATETIME2(3) NOT NULL, dto DATETIMEOFFSET(3) NOT NULL, ti TIME(0) NOT NULL, x DECIMAL(9,2) NOT NULL, b BIT NOT NULL);
        GO
        INSERT INTO dbo.T (Id, n, d, dt, sdt, d2, dto, ti, x, b) VALUES
            (1, 5, '2024-01-05', '2024-01-05T15:00:00', '2024-01-05T15:00:00', '2024-01-05T15:00:00', '2024-01-05T15:00:00+00:00', '15:00:00', 5.00, 1),
            (2, 10, '2024-02-01', '2024-02-01T09:30:00', '2024-02-01T09:30:00', '2024-02-01T09:30:00', '2024-02-01T09:30:00+00:00', '09:30:00', 10.00, 0),
            (3, 2, '2023-12-31', '2023-12-31T21:45:00', '2023-12-31T21:45:00', '2023-12-31T21:45:00', '2023-12-31T21:45:00+00:00', '21:45:00', 2.50, 1),
            (4, 7, '2024-01-15', '2024-01-15T03:15:00', '2024-01-15T03:15:00', '2024-01-15T03:15:00', '2024-01-15T03:15:00+00:00', '03:15:00', 7.25, 0);
        GO

        """;

    private static string ProcedureDdl(OrderCase c) =>
        $"CREATE PROCEDURE dbo.P_{c.Name} AS BEGIN\nDECLARE @Style INT = 103;\nSELECT {c.Distinct}{c.Top}{c.Select} FROM dbo.T AS t ORDER BY {c.OrderBy};\nEND;\nGO\n";

    private static async Task<HashSet<string>> FlaggedProceduresAsync()
    {
        var report = await EngineAuthoritativeScan.ScanAsync(FullDdl);
        return [.. report.FindingsByRuleId.Values.SelectMany(findings => findings).OfType<ControlFlowRiskFinding>().Where(f => f.RuleId == RuleId).Select(f => f.ModuleQualifiedName)];
    }

    private static string Order(IEnumerable<object?[]> rows) => string.Join("|", rows.Select(row => string.Join(",", row.Select(value => Convert.ToString(value, System.Globalization.CultureInfo.InvariantCulture)))));

    [Theory]
    [MemberData(nameof(CaseNames))]
    public async Task ScannerReportsTheNameExactlyWhereTheEngineSortsTheConvertedTextInsteadOfTheColumn(string name)
    {
        var match = Cases.Single(c => c.Name == name);

        var viaProcedure = Order(await RowsAsync($"EXEC dbo.P_{name};"));
        var viaColumn = Order(await RowsAsync($"DECLARE @Style INT = 103; SELECT {match.Top}{match.Select} FROM dbo.T AS t ORDER BY {match.Reference};"));
        var flagged = (await FlaggedProcedures.Value).Contains($"dbo.P_{name}");

        Assert.Equal(match.EngineDiffers, viaProcedure != viaColumn);
        Assert.Equal(match.Flagged, flagged);
    }
}
