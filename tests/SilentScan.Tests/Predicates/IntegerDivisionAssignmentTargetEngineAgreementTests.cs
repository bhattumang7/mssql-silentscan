using SilentScan.Core.Predicates;
using SilentScan.Tests.Support;
using SilentScan.Verify;

namespace SilentScan.Tests.Predicates;

[Trait("Category", "Oracle")]
[Trait("Rule", FindingRuleIds.ControlFlowRiskIntegerDivisionConvertedToFractionRuleId)]
public abstract class IntegerDivisionAssignmentTargetEngineAgreementTests : OracleTestFixture
{
    private const string RuleId = FindingRuleIds.ControlFlowRiskIntegerDivisionConvertedToFractionRuleId;

    private const string Declared = "DECLARE @a INT = 7, @b INT = 2;";

    private sealed record Case(string Name, string Body, string Value, bool Flagged);

    private static readonly Case[] Cases =
    [
        new("DeclareInitializer", Declared + " DECLARE @r DECIMAL(9, 2) = @a / @b; SELECT @r;", "3.00", true),
        new("SetDecimalVariable", Declared + " DECLARE @r DECIMAL(9, 2); SET @r = @a / @b; SELECT @r;", "3.00", true),
        new("SetFloatVariable", Declared + " DECLARE @r FLOAT; SET @r = @a / @b; SELECT @r;", "3", true),
        new("SetMoneyVariable", Declared + " DECLARE @r MONEY; SET @r = @a / @b; SELECT @r;", "3.0000", true),
        new("UpdateDecimalColumn", "UPDATE dbo.T SET D = A / B; SELECT TOP (1) D FROM dbo.T;", "3.00", true),
        new("UpdateWithDecimalFactor", "UPDATE dbo.T SET D = A * 1.0 / B; SELECT TOP (1) D FROM dbo.T;", "3.50", false),
        new("SetIntegerVariable", Declared + " DECLARE @r INT; SET @r = @a / @b; SELECT @r;", "3", false),
        new("SetScaleZeroVariable", Declared + " DECLARE @r DECIMAL(9, 0); SET @r = @a / @b; SELECT @r;", "3", false),
        new("DeclareLiteralsOnly", "DECLARE @r DECIMAL(9, 2) = 7 / 2; SELECT @r;", "3.00", false),
        new("SetWithDecimalFactor", Declared + " DECLARE @r DECIMAL(9, 2); SET @r = @a * 1.0 / @b; SELECT @r;", "3.50", false),
    ];

    protected override string Ddl => FullDdl;

    private static string FullDdl =>
        "CREATE TABLE dbo.T (A INT NOT NULL, B INT NOT NULL, D DECIMAL(9, 2) NULL);\nGO\n"
        + string.Concat(Cases.Select(c => $"CREATE PROCEDURE dbo.P_{c.Name} AS BEGIN {c.Body} END\nGO\n"));

    protected override async Task SeedAsync() =>
        await ExecuteAsync("INSERT INTO dbo.T (A, B) VALUES (7, 2);");

    public static TheoryData<string> CaseNames() => [.. Cases.Select(c => c.Name)];

    [Theory]
    [MemberData(nameof(CaseNames))]
    public async Task ScannerReportsTheAssignmentExactlyWhereTheEngineDividesIntegersBeforeTheTargetConversion(string name)
    {
        var match = Cases.Single(c => c.Name == name);
        var rows = await RowsAsync(match.Body);
        var value = Convert.ToString(rows[^1][0], System.Globalization.CultureInfo.InvariantCulture);

        var report = await EngineAuthoritativeScan.ScanOnAsync(FullDdl, Options, null);
        var flagged = report.FindingsByRuleId.Values.SelectMany(findings => findings).OfType<ControlFlowRiskFinding>()
            .Any(f => f.RuleId == RuleId && f.ModuleQualifiedName == $"dbo.P_{name}");

        Assert.Equal(match.Value, value);
        Assert.Equal(match.Flagged, flagged);
    }
}

public sealed class IntegerDivisionAssignmentTargetOnDockerTests : IntegerDivisionAssignmentTargetEngineAgreementTests
{
}

public sealed class IntegerDivisionAssignmentTargetOnLatestTests : IntegerDivisionAssignmentTargetEngineAgreementTests
{
    protected override SqlServerOptions Options => SqlServerOptions.LocalDockerLatest;
}
