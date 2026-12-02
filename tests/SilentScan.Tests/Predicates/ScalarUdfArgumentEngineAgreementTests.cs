using SilentScan.Core.Predicates;
using SilentScan.Tests.Support;
using SilentScan.Verify;

namespace SilentScan.Tests.Predicates;

[Trait("Category", "Oracle")]
[Trait("Rule", FindingRuleIds.ScalarFunctionArgumentMismatchRuleId)]
public abstract class ScalarUdfArgumentEngineAgreementTests : OracleTestFixture
{
    private const int ArithmeticOverflow = 220;

    private const int RoundAbortError = 8115;

    private sealed record Case(string Name, string Call, string? Value, int? Error, bool Flagged);

    private static readonly Case[] Cases =
    [
        new("ColumnToVarchar3", "SELECT dbo.f_vc3(S) FROM dbo.T;", "hel", null, true),
        new("VariableToVarchar3", "DECLARE @v VARCHAR(10) = 'hello'; SELECT dbo.f_vc3(@v);", "hel", null, true),
        new("ColumnToDecimal52", "SELECT dbo.f_dec52(D) FROM dbo.T;", "1.2300", null, true),
        new("VariableToDecimal52", "DECLARE @v DECIMAL(10,4) = 1.2345; SELECT dbo.f_dec52(@v);", "1.2300", null, true),
        new("ColumnToVarchar10", "SELECT dbo.f_vc10(S) FROM dbo.T;", "hello", null, false),
        new("ColumnToTinyint", "SELECT dbo.f_tiny(I) FROM dbo.T;", null, ArithmeticOverflow, false),
        new("LiteralToVarchar3", "SELECT dbo.f_vc3('hello');", "hel", null, true),
        new("ColumnToDecimal52UnderRoundAbort", "SET NUMERIC_ROUNDABORT ON; SELECT dbo.f_dec52(D) FROM dbo.T;", null, RoundAbortError, false),
        new("LiteralThatFits", "SELECT dbo.f_vc3('hel');", "hel", null, false),
        new("DatetimeToVarchar255", "SELECT dbo.f_vc255(Dt) FROM dbo.T;", "Jan  2 2020  3:04AM", null, true),
        new("MoneyToVarchar255", "SELECT dbo.f_vc255(M) FROM dbo.T;", "1234.57", null, true),
        new("NvarcharToVarchar255", "SELECT dbo.f_vc255(N) FROM dbo.T;", "px", null, true),
        new("FloatToVarchar255", "SELECT dbo.f_vc255(Fl) FROM dbo.T;", "1234.57", null, true),
        new("DatetimeToDate", "SELECT dbo.f_date(Dt) FROM dbo.T;", "2020-01-02", null, true),
        new("DateToVarchar255", "SELECT dbo.f_vc255(Dd) FROM dbo.T;", "2020-01-02", null, false),
        new("IntToVarchar255", "SELECT dbo.f_vc255(I) FROM dbo.T;", "300", null, false),
        new("GuidToVarchar255", "SELECT dbo.f_vc255(G) FROM dbo.T;", "6F9619FF-8B86-D011-B42D-00C04FC964FF", null, false),
        new("DecimalToVarchar255", "SELECT dbo.f_vc255(D) FROM dbo.T;", "1.2345", null, false),
        new("BigintToVarchar255", "SELECT dbo.f_vc255(B) FROM dbo.T;", "9223372036854775807", null, false),
        new("BitToVarchar255", "SELECT dbo.f_vc255(Bt) FROM dbo.T;", "1", null, false),
    ];

    protected override string Ddl => FullDdl;

    private static string FullDdl =>
        "CREATE TABLE dbo.T (S VARCHAR(10) NOT NULL, D DECIMAL(10,4) NOT NULL, I INT NOT NULL, Dt DATETIME NOT NULL, M MONEY NOT NULL, N NVARCHAR(20) NOT NULL, Fl FLOAT NOT NULL, Dd DATE NOT NULL, G UNIQUEIDENTIFIER NOT NULL, B BIGINT NOT NULL, Bt BIT NOT NULL);\nGO\n"
        + "INSERT INTO dbo.T VALUES ('hello', 1.2345, 300, '2020-01-02 03:04:05.678', 1234.5678, NCHAR(960) + N'x', 1234.5678901, '2020-01-02', '6F9619FF-8B86-D011-B42D-00C04FC964FF', 9223372036854775807, 1);\nGO\n"
        + "CREATE FUNCTION dbo.f_vc3 (@p VARCHAR(3)) RETURNS VARCHAR(10) AS BEGIN RETURN @p; END\nGO\n"
        + "CREATE FUNCTION dbo.f_date (@p DATE) RETURNS VARCHAR(10) AS BEGIN RETURN CONVERT(VARCHAR(10), @p, 23); END\nGO\n"
        + "CREATE FUNCTION dbo.f_vc255(@p VARCHAR(255)) RETURNS VARCHAR(255) AS BEGIN RETURN @p; END\nGO\n"
        + "CREATE FUNCTION dbo.f_vc10 (@p VARCHAR(10)) RETURNS VARCHAR(10) AS BEGIN RETURN @p; END\nGO\n"
        + "CREATE FUNCTION dbo.f_dec52 (@p DECIMAL(5,2)) RETURNS DECIMAL(10,4) AS BEGIN RETURN @p; END\nGO\n"
        + "CREATE FUNCTION dbo.f_tiny (@p TINYINT) RETURNS INT AS BEGIN RETURN @p; END\nGO\n"
        + string.Concat(Cases.Select(c => $"CREATE PROCEDURE dbo.P_{c.Name} AS BEGIN {c.Call} END\nGO\n"));

    public static TheoryData<string> CaseNames() => [.. Cases.Select(c => c.Name)];

    [Theory]
    [MemberData(nameof(CaseNames))]
    public async Task ScannerFlagsTheArgumentExactlyWhereTheEngineSilentlyCutsIt(string name)
    {
        var match = Cases.Single(c => c.Name == name);
        var error = await SqlErrorNumberAsync(match.Call);
        string? value = null;
        if (error is null)
        {
            var rows = await RowsAsync(match.Call);
            value = Convert.ToString(rows[^1][0], System.Globalization.CultureInfo.InvariantCulture);
        }

        var report = await EngineAuthoritativeScan.ScanOnAsync(FullDdl, Options, null);
        var flagged = report.FindingsByRuleId.Values.SelectMany(findings => findings).OfType<TvfCallArgumentMismatchFinding>()
            .Any(f => f.RuleId == FindingRuleIds.ScalarFunctionArgumentMismatchRuleId && f.SourcePath == $"dbo.P_{name}");

        Assert.Equal(match.Error, error);
        Assert.Equal(match.Value, value);
        Assert.Equal(match.Flagged, flagged);
    }
}

public sealed class ScalarUdfArgumentOnDockerTests : ScalarUdfArgumentEngineAgreementTests
{
}

public sealed class ScalarUdfArgumentOnLatestTests : ScalarUdfArgumentEngineAgreementTests
{
    protected override SqlServerOptions Options => SqlServerOptions.LocalDockerLatest;
}
