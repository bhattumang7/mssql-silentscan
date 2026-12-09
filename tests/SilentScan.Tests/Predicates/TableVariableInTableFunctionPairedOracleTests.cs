using SilentScan.Core.Predicates;
using SilentScan.Tests.Support;

namespace SilentScan.Tests.Predicates;

[Trait("Category", "Oracle")]
[Trait("Rule", FindingRuleIds.QueryAntiPatternTableVariableInFunctionEstimateRuleId)]
public sealed class TableVariableInTableFunctionPairedOracleTests : RuleOracle
{
    private const string Base = """
        CREATE TABLE dbo.Big (Id INT NOT NULL PRIMARY KEY, Pad CHAR(200) NOT NULL DEFAULT 'x');
        GO
        INSERT INTO dbo.Big (Id) SELECT TOP (60000) ROW_NUMBER() OVER (ORDER BY (SELECT NULL)) FROM sys.all_objects a CROSS JOIN sys.all_objects b;
        GO
        """;

    private const string Function = Base + "\nCREATE FUNCTION dbo.F() RETURNS @r TABLE (Id INT) AS BEGIN DECLARE @t TABLE (Id INT); INSERT INTO @t SELECT TOP (20000) Id FROM dbo.Big; INSERT INTO @r SELECT b.Id FROM dbo.Big b JOIN @t t ON b.Id = t.Id; RETURN; END\nGO\n";

    private const string Procedure = Base + "\nCREATE PROCEDURE dbo.P AS BEGIN DECLARE @t TABLE (Id INT); INSERT INTO @t SELECT TOP (20000) Id FROM dbo.Big; SELECT COUNT(*) AS C FROM dbo.Big b JOIN @t t ON b.Id = t.Id; END\nGO\n";

    private const string Joined = "table-variable-joined-inside-a-table-function";

    private const string Statement = "SELECT COUNT(*) AS C FROM (VALUES (1)) AS v (x) CROSS APPLY dbo.F();";

    protected override int? MinimumCompatibilityLevel => 150;

    protected override IReadOnlyList<Func<IFinding, IFinding>> ClaimMutations { get; } =
    [
        finding => ((QueryAntiPatternFinding)finding) with { SourcePath = "dbo.Other" },
        finding => ((QueryAntiPatternFinding)finding) with { DetailText = "@missing" },
    ];

    protected override IReadOnlyList<OracleCase> FiringCases { get; } =
    [
        new(Joined, Function, Statement),
    ];

    protected override IReadOnlyList<SilentCase> SilentCases { get; } =
    [
        new(new("table-variable-joined-in-a-procedure", Procedure, "EXEC dbo.P;"), Joined, OwnSetup: true),
    ];
}
