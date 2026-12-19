using SilentScan.Core.Predicates;
using SilentScan.Tests.Support;

namespace SilentScan.Tests.Predicates;

[Trait("Category", "Oracle")]
[Trait("Rule", FindingRuleIds.ControlFlowRiskIntegerRadiansDegreesRuleId)]
public sealed class IntegerRadiansDegreesPairedOracleTests : RuleOracle
{
    private const string RadiansOfInteger = "radians-of-an-integer-column";

    private const string Statement = "EXEC dbo.P;";

    protected override IReadOnlyList<Func<IFinding, IFinding>> ClaimMutations { get; } =
    [
        finding => ((ControlFlowRiskFinding)finding) with { SourcePath = "dbo.Other" },
        finding => ((ControlFlowRiskFinding)finding) with { RewritableFragmentText = "RADIANS(Never)" },
    ];

    protected override IReadOnlyList<OracleCase> FiringCases { get; } =
    [
        new(RadiansOfInteger, Module("RADIANS(N)"), Statement),
        new("degrees-of-an-integer-column", Module("DEGREES(N)"), Statement),
        new("radians-of-an-integer-literal", Module("RADIANS(180)"), Statement),
        new("radians-of-a-negative-literal", Module("RADIANS(-180)"), Statement),
        new("radians-of-a-money-column", Module("RADIANS(M)"), Statement),
        new("degrees-of-a-smallmoney-column", Module("DEGREES(Sn)"), Statement),
        new("degrees-of-a-tinyint-column", Module("DEGREES(Ti)"), Statement),
        new("radians-of-a-smallint-column", Module("RADIANS(Sm)"), Statement),
        new("radians-of-a-bigint-column", Module("RADIANS(Bg)"), Statement),
        new("radians-of-an-integer-expression", Module("RADIANS(N + 90)"), Statement),
        new("radians-of-an-integer-variable", Procedure("DECLARE @v INT = 180; SELECT RADIANS(@v) AS V;"), Statement),
        new("degrees-of-a-smallint-variable", Procedure("DECLARE @v SMALLINT = 1; SELECT DEGREES(@v) AS V;"), Statement),
    ];

    protected override IReadOnlyList<SilentCase> SilentCases { get; } =
    [
        new(new("radians-of-a-float-column", Module("RADIANS(F)"), Statement), RadiansOfInteger, OwnSetup: true),
        new(new("radians-of-a-decimal-column", Module("RADIANS(D)"), Statement), RadiansOfInteger, OwnSetup: true),
        new(new("radians-of-an-integer-column-cast-to-float", Module("RADIANS(CAST(N AS FLOAT))"), Statement), RadiansOfInteger, OwnSetup: true),
        new(new("radians-of-a-float-variable", Procedure("DECLARE @v FLOAT = 180; SELECT RADIANS(@v) AS V;"), Statement), "radians-of-an-integer-variable", OwnSetup: true),
        new(new("radians-of-an-integer-literal-with-a-fraction", Module("RADIANS(180.0)"), Statement), "radians-of-an-integer-literal", OwnSetup: true),
    ];

    private static string Procedure(string body) => $"CREATE PROCEDURE dbo.P AS BEGIN\n{body}\nEND\nGO\n";

    private static string Module(string expression) =>
        "CREATE TABLE dbo.T (I INT NOT NULL, N INT NOT NULL, Ti TINYINT NOT NULL, Sm SMALLINT NOT NULL, Bg BIGINT NOT NULL, D DECIMAL(9, 2) NOT NULL, F FLOAT NOT NULL, M MONEY NOT NULL, Sn SMALLMONEY NOT NULL);\nGO\n"
        + "INSERT INTO dbo.T (I, N, Ti, Sm, Bg, D, F, M, Sn) VALUES (1, 180, 45, 90, 180, 180, 180, 45, 1), (2, 1, 90, 1, 1, 1, 1, 7, 3);\nGO\n"
        + $"CREATE PROCEDURE dbo.P AS BEGIN\nSELECT I, {expression} AS V FROM dbo.T ORDER BY I;\nEND\nGO\n";
}
