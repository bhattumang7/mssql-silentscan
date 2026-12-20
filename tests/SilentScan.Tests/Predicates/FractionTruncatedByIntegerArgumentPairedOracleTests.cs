using SilentScan.Core.Predicates;
using SilentScan.Tests.Support;

namespace SilentScan.Tests.Predicates;

[Trait("Category", "Oracle")]
[Trait("Rule", FindingRuleIds.ControlFlowRiskFractionTruncatedByIntegerArgumentRuleId)]
public sealed class FractionTruncatedByIntegerArgumentPairedOracleTests : RuleOracle
{
    private const string Fired = "decimal-value-as-integer-argument";

    private const string Statement = "EXEC dbo.P;";

    protected override IReadOnlyList<Func<IFinding, IFinding>> ClaimMutations { get; } =
    [
        finding => ((ControlFlowRiskFinding)finding) with { SourcePath = "dbo.Other" },
        finding => ((ControlFlowRiskFinding)finding) with { RewritableFragmentText = "NEVER" },
    ];

    protected override IReadOnlyList<OracleCase> FiringCases { get; } =
    [
        new(Fired, Module("DECLARE @f decimal(3,1) = 0.5;\nSELECT ROUND(2.567, 2, @f) AS V;"), Statement),
        new("arithmetic-left-length", Module("DECLARE @f decimal(3,1) = 2.5;\nSELECT LEFT('abcdef', @f * 1) AS V;"), Statement, Fired),
        new("float-left-length", Module("DECLARE @f float = 2.5;\nSELECT LEFT('abcdef', @f) AS V;"), Statement, Fired),
        new("real-replicate-count", Module("DECLARE @f real = 2.5;\nSELECT REPLICATE('x', @f) AS V;"), Statement, Fired),
        new("decimal-substring-start", Module("DECLARE @f decimal(3,1) = 2.5;\nSELECT SUBSTRING('abcdef', @f, 2) AS V;"), Statement, Fired),
        new("decimal-left-length", Module("DECLARE @f decimal(3,1) = 2.5;\nSELECT LEFT('abcdef', @f) AS V;"), Statement, Fired),
        new("decimal-replicate-count", Module("DECLARE @f decimal(3,1) = 2.5;\nSELECT REPLICATE('x', @f) AS V;"), Statement, Fired),
        new("decimal-space-count", Module("DECLARE @f decimal(3,1) = 2.5;\nSELECT DATALENGTH(SPACE(@f)) AS V;"), Statement, Fired),
        new("decimal-stuff-length", Module("DECLARE @f decimal(3,1) = 2.5;\nSELECT STUFF('abcdef', 1, @f, '') AS V;"), Statement, Fired),
        new("decimal-date-part", Module("DECLARE @f decimal(3,1) = 2.5;\nSELECT DATEFROMPARTS(2024, @f, 1) AS V;"), Statement, Fired),
    ];

    protected override IReadOnlyList<SilentCase> SilentCases { get; } =
    [
        new(new("integer-value-as-argument", Module("DECLARE @f int = 0;\nSELECT ROUND(2.567, 2, @f) AS V;"), Statement), Fired, OwnSetup: true),
    ];

    private static string Module(string statement) =>
        "CREATE PROCEDURE dbo.P AS BEGIN\n" + statement + "\nEND\nGO\n";
}
