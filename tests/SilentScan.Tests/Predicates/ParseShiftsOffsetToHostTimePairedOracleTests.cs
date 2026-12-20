using SilentScan.Core.Predicates;
using SilentScan.Tests.Support;

namespace SilentScan.Tests.Predicates;

[Trait("Category", "Oracle")]
[Trait("Rule", FindingRuleIds.ControlFlowRiskParseShiftsOffsetToHostTimeRuleId)]
public sealed class ParseShiftsOffsetToHostTimePairedOracleTests : RuleOracle
{
    private const string Fired = "offset-parsed-into-datetime2";

    private const string Statement = "EXEC dbo.P;";

    protected override IReadOnlyList<Func<IFinding, IFinding>> ClaimMutations { get; } =
    [
        finding => ((ControlFlowRiskFinding)finding) with { SourcePath = "dbo.Other" },
        finding => ((ControlFlowRiskFinding)finding) with { RewritableFragmentText = "NEVER" },
    ];

    protected override IReadOnlyList<OracleCase> FiringCases { get; } =
    [
        new(Fired, Module("SELECT PARSE('2026-03-01 10:00 +05:00' AS datetime2) AS V;"), Statement),
        new("offset-parsed-into-date", Module("SELECT PARSE('2026-03-01 01:00 +05:00' AS date) AS V;"), Statement, Fired),
        new("offset-parsed-into-time", Module("SELECT PARSE('2026-03-01 01:00 +05:00' AS time) AS V;"), Statement, Fired),
    ];

    protected override IReadOnlyList<SilentCase> SilentCases { get; } =
    [
        new(new("offset-parsed-into-datetimeoffset", Module("SELECT PARSE('2026-03-01 10:00 +05:00' AS datetimeoffset) AS V;"), Statement), Fired, OwnSetup: true),
    ];

    private static string Module(string statement) =>
        "CREATE PROCEDURE dbo.P AS BEGIN\n" + statement + "\nEND\nGO\n";
}
