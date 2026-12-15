using SilentScan.Core.Predicates;
using SilentScan.Tests.Support;
using SilentScan.Verify;

namespace SilentScan.Tests.Predicates;

[Trait("Category", "Oracle")]
[Trait("Rule", FindingRuleIds.QueryAntiPatternTableVariableLowCompatEstimateRuleId)]
public sealed class TableVariableWithTableValuedParameterPairedOracleTests : RuleOracle
{
    private const string Base = """
        CREATE TABLE dbo.Big (Id INT NOT NULL PRIMARY KEY, Pad CHAR(200) NOT NULL DEFAULT 'x');
        GO
        INSERT INTO dbo.Big (Id) SELECT TOP (60000) ROW_NUMBER() OVER (ORDER BY (SELECT NULL)) FROM sys.all_objects a CROSS JOIN sys.all_objects b;
        GO
        CREATE TYPE dbo.IdList AS TABLE (Id INT NOT NULL);
        GO
        """;

    private const string SharedStatement = "SELECT b.Id FROM dbo.Big b JOIN @t t ON b.Id = t.Id JOIN @list l ON l.Id = b.Id;";

    private const string SeparateStatements = "SELECT b.Id FROM dbo.Big b JOIN @t t ON b.Id = t.Id; SELECT l.Id FROM @list l;";

    private const string FixedByParameter = "table-variable-read-with-a-table-valued-parameter";

    private const string Statement = "EXEC dbo.Caller;";

    private static string Procedure(string body) =>
        Base + "\nCREATE PROCEDURE dbo.P @list dbo.IdList READONLY AS BEGIN DECLARE @t TABLE (Id INT); INSERT INTO @t SELECT TOP (20000) Id FROM dbo.Big; "
        + body + " END\nGO\n"
        + "CREATE PROCEDURE dbo.Caller AS BEGIN DECLARE @ids dbo.IdList; INSERT INTO @ids SELECT TOP (20000) Id FROM dbo.Big; EXEC dbo.P @ids; END\nGO\n";

    protected override int? MinimumCompatibilityLevel => 150;

    protected override IReadOnlyList<Func<IFinding, IFinding>> ClaimMutations { get; } =
    [
        finding => ((QueryAntiPatternFinding)finding) with { SourcePath = "dbo.Other" },
        finding => ((QueryAntiPatternFinding)finding) with { DetailText = "@missing" },
    ];

    protected override IReadOnlyList<OracleCase> FiringCases { get; } =
    [
        new(FixedByParameter, Procedure(SharedStatement), Statement),
    ];

    protected override IReadOnlyList<SilentCase> SilentCases { get; } =
    [
        new(new("table-valued-parameter-read-by-another-statement", Procedure(SeparateStatements), Statement), FixedByParameter, OwnSetup: true),
    ];
}
