using SilentScan.Core.Predicates;
using SilentScan.Tests.Support;
using SilentScan.Verify;

namespace SilentScan.Tests.Predicates;

[Trait("Category", "Oracle")]
[Trait("Rule", FindingRuleIds.DateTimeEqualityRuleId)]
public sealed class DateTimeEqualityPairedOracleTests : RuleOracle
{
    private const string Firing = "datetime-compared-with-finer-type";

    protected override int? MinimumCompatibilityLevel => 130;

    protected override IReadOnlyList<Func<IFinding, IFinding>> ClaimMutations { get; } =
    [
        finding => ((DateTimeEqualityFinding)finding) with { FinerOperand = "@other" },
        finding => ((DateTimeEqualityFinding)finding) with { SourcePath = "dbo.Other" },
    ];

    protected override IReadOnlyList<OracleCase> FiringCases { get; } =
    [
        Case(Firing, "DATETIME2(3)", "At = @at"),
        Case("six-decimal-places", "DATETIME2(6)", "At = @at", proves: Firing),
        Case("copy-of-the-stored-value", "DATETIME2(7)", "At = @at", "@source", Firing),
    ];

    protected override IReadOnlyList<SilentCase> SilentCases { get; } =
    [
        new(Case("scale-below-milliseconds", "DATETIME2(2)", "At = @at"), Firing, OwnSetup: true),
        new(Case("converted-to-datetime", "DATETIME2(3)", "At = CAST(@at AS DATETIME)"), Firing, OwnSetup: true),
    ];

    private static OracleCase Case(string name, string type, string predicate, string initialValue = "'2024-01-01T10:00:00.013'", string? proves = null) =>
        new(
            name,
            "CREATE TABLE dbo.Events (Id INT NOT NULL, At DATETIME NOT NULL);\nGO\nINSERT dbo.Events (Id, At) VALUES (1, '2024-01-01T10:00:00.013');\nGO\n"
            + $"CREATE PROCEDURE dbo.P AS BEGIN DECLARE @source DATETIME = '2024-01-01T10:00:00.013'; DECLARE @at {type} = {initialValue}; SELECT Id FROM dbo.Events WHERE {predicate}; END\nGO\n",
            "EXEC dbo.P;",
            proves);

    [Fact]
    public async Task IsNotDistinctFrom_DatetimeComparedWithDatetime2_FiresAndEngineRounds()
    {
        var sql = """
            CREATE TABLE dbo.EventsDistinct (Id INT NOT NULL, At DATETIME NOT NULL);
            GO
            INSERT dbo.EventsDistinct (Id, At) VALUES (1, '2024-01-01T10:00:00.013');
            GO
            CREATE PROCEDURE dbo.P_Distinct AS
            BEGIN
                DECLARE @at DATETIME2(3) = '2024-01-01T10:00:00.013';
                SELECT Id FROM dbo.EventsDistinct WHERE At IS NOT DISTINCT FROM @at;
            END
            GO
            """;
        var report = await EngineAuthoritativeScan.ScanOnAsync(sql, SqlServerOptions.LocalDockerLatest, compatibilityLevel: 160);
        Assert.Contains(
            report.FindingsByRuleId.Values.SelectMany(f => f).OfType<DateTimeEqualityFinding>(),
            f => f.FinerOperand == "@at");
    }
}
