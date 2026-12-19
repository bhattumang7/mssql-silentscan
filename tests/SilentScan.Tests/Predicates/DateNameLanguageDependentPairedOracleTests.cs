using SilentScan.Core.Predicates;
using SilentScan.Tests.Support;

namespace SilentScan.Tests.Predicates;

[Trait("Category", "Oracle")]
[Trait("Rule", FindingRuleIds.ControlFlowRiskDateNameLanguageDependentRuleId)]
public sealed class DateNameLanguageDependentPairedOracleTests : RuleOracle
{
    private const string Fired = "name-compared-with-text";

    private const string Statement = "EXEC dbo.P;";

    protected override IReadOnlyList<Func<IFinding, IFinding>> ClaimMutations { get; } =
    [
        finding => ((ControlFlowRiskFinding)finding) with { SourcePath = "dbo.Other" },
    ];

    protected override IReadOnlyList<OracleCase> FiringCases { get; } =
    [
        new(Fired, Module("CASE WHEN DATENAME(month, '20240501') = 'May' THEN 1 ELSE 0 END"), Statement),
        new("name-in-a-list", Module("CASE WHEN DATENAME(weekday, '20240506') IN ('Monday', 'Friday') THEN 1 ELSE 0 END"), Statement, "name-compared-with-text"),
    ];

    protected override IReadOnlyList<SilentCase> SilentCases { get; } =
    [
        new(new("year-compared-with-text", Module("CASE WHEN DATENAME(year, '20240501') = '2024' THEN 1 ELSE 0 END"), Statement), Fired, OwnSetup: true),
    ];

    private static string Module(string expression) =>
        $"CREATE PROCEDURE dbo.P AS BEGIN\nSELECT {expression} AS V;\nEND\nGO\n";
}
