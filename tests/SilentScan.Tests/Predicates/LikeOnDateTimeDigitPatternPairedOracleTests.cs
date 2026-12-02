using SilentScan.Core.Predicates;
using SilentScan.Tests.Support;

namespace SilentScan.Tests.Predicates;

[Trait("Category", "Oracle")]
[Trait("Rule", FindingRuleIds.ControlFlowRiskLikeOnDateTimeDigitPatternRuleId)]
public sealed class LikeOnDateTimeDigitPatternPairedOracleTests : RuleOracle
{
    private const string DateTimeIso = "datetime-column-and-iso-pattern";

    private const string Statement = "EXEC dbo.P;";

    protected override IReadOnlyList<Func<IFinding, IFinding>> ClaimMutations { get; } =
    [
        finding => ((ControlFlowRiskFinding)finding) with { SourcePath = "dbo.Other" },
        finding => ((ControlFlowRiskFinding)finding) with { RewritableFragmentText = "'never written'" },
    ];

    protected override IReadOnlyList<OracleCase> FiringCases { get; } =
    [
        new(DateTimeIso, Module("Dt LIKE '2024-01%'"), Statement),
        new("smalldatetime-column-and-iso-pattern", Module("Sdt LIKE '2024-01%'"), Statement),
        new("datetime-column-and-year-pattern", Module("Dt LIKE '2024%'"), Statement),
        new("datetime-column-and-single-digit-pattern", Module("Dt LIKE '5%'"), Statement),
        new("datetime-column-and-national-pattern", Module("Dt LIKE N'2024-01%'"), Statement),
        new("datetime-column-and-not-like", Module("Dt NOT LIKE '2024-01%'"), Statement),
    ];

    protected override IReadOnlyList<SilentCase> SilentCases { get; } =
    [
        new(new("month-name-pattern", Module("Dt LIKE 'Jan%'"), Statement), DateTimeIso, OwnSetup: true),
        new(new("leading-wildcard-pattern", Module("Dt LIKE '%2024%'"), Statement), DateTimeIso, OwnSetup: true),
        new(new("datetime2-column", Module("D2 LIKE '2024-01%'"), Statement), DateTimeIso, OwnSetup: true),
        new(new("date-column", Module("D LIKE '2024-01%'"), Statement), DateTimeIso, OwnSetup: true),
        new(new("varchar-column", Module("V LIKE '2024-01%'"), Statement), DateTimeIso, OwnSetup: true),
    ];

    private static string Module(string predicate) =>
        "CREATE TABLE dbo.T (Id INT NOT NULL, Dt DATETIME NOT NULL, Sdt SMALLDATETIME NOT NULL, D2 DATETIME2(0) NOT NULL, D DATE NOT NULL, V VARCHAR(30) NOT NULL);\nGO\n"
        + "INSERT INTO dbo.T (Id, Dt, Sdt, D2, D, V) VALUES (1, '2024-01-05T10:30:00', '2024-01-05T10:30:00', '2024-01-05T10:30:00', '2024-01-05', '2024-01-05');\nGO\n"
        + $"CREATE PROCEDURE dbo.P AS BEGIN\nSELECT Id FROM dbo.T WHERE {predicate};\nEND\nGO\n";
}
