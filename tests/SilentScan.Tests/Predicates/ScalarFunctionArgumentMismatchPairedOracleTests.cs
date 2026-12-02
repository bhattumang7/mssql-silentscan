using SilentScan.Core.Predicates;
using SilentScan.Tests.Support;

namespace SilentScan.Tests.Predicates;

[Trait("Category", "Oracle")]
[Trait("Rule", FindingRuleIds.ScalarFunctionArgumentMismatchRuleId)]
public sealed class ScalarFunctionArgumentMismatchPairedOracleTests : RuleOracle
{
    private const string Short = "CREATE FUNCTION dbo.Fn (@p VARCHAR(3)) RETURNS VARCHAR(10) AS BEGIN RETURN @p; END\nGO\nCREATE PROCEDURE dbo.Caller AS BEGIN DECLARE @v VARCHAR(10) = 'abcdefghij'; SELECT dbo.Fn(@v) AS V; END\nGO\n";

    private const string Full = "CREATE FUNCTION dbo.Fn (@p VARCHAR(10)) RETURNS VARCHAR(10) AS BEGIN RETURN @p; END\nGO\nCREATE PROCEDURE dbo.Caller AS BEGIN DECLARE @v VARCHAR(10) = 'abcdefghij'; SELECT dbo.Fn(@v) AS V; END\nGO\n";

    private const string Truncated = "scalar-function-argument-longer-than-the-function-parameter";

    private const string Statement = "EXEC dbo.Caller;";

    protected override IReadOnlyList<Func<IFinding, IFinding>> ClaimMutations { get; } =
    [
        finding => ((TvfCallArgumentMismatchFinding)finding) with { CalleeQualifiedName = "dbo.Other" },
        finding => ((TvfCallArgumentMismatchFinding)finding) with { FormalParameterName = "@other" },
    ];

    protected override IReadOnlyList<OracleCase> FiringCases { get; } =
    [
        new(Truncated, Short, Statement),
    ];

    protected override IReadOnlyList<SilentCase> SilentCases { get; } =
    [
        new(new("scalar-function-argument-fits-the-function-parameter", Full, Statement), Truncated, OwnSetup: true),
    ];
}
