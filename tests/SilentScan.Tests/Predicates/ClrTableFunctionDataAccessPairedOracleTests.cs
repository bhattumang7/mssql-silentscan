using SilentScan.Core.Predicates;
using SilentScan.Tests.Support;

namespace SilentScan.Tests.Predicates;

[Trait("Category", "Oracle")]
[Trait("Rule", FindingRuleIds.ForcedSerialClrTableFunctionDataAccessRuleId)]
[Collection(ClrServerSettings.Collection)]
public sealed class ClrTableFunctionDataAccessPairedOracleTests : RuleOracle, IAsyncLifetime
{
    private const string Fired = "statement-reading-a-clr-table-function-with-data-access";

    private const string Statement = "EXEC dbo.P;";

    private readonly ClrServerSettings _clr = new("ProbeClrTvf.dll");

    public Task InitializeAsync() => _clr.EnableAsync();

    public Task DisposeAsync() => _clr.RestoreAsync();

    protected override IReadOnlyList<Func<IFinding, IFinding>> ClaimMutations { get; } =
    [
        finding => ((ForcedSerialFinding)finding) with { SourcePath = "dbo.Other" },
        finding => ((ForcedSerialFinding)finding) with { DetailText = "dbo.Missing" },
    ];

    protected override IReadOnlyList<OracleCase> FiringCases =>
    [
        new(Fired, Module("UserReadRows"), Statement),
        new("statement-reading-a-clr-table-function-with-system-data-access", Module("SysReadRows"), Statement),
    ];

    protected override IReadOnlyList<SilentCase> SilentCases =>
    [
        new(new("statement-reading-a-clr-table-function-without-data-access", Module("NoAccessRows"), Statement), Fired, OwnSetup: true),
    ];

    private string Module(string function) =>
        "CREATE TABLE dbo.Big (Id INT NOT NULL PRIMARY KEY, Grp INT NOT NULL);\nGO\n"
        + "INSERT INTO dbo.Big SELECT TOP (100000) ROW_NUMBER() OVER (ORDER BY (SELECT NULL)), ROW_NUMBER() OVER (ORDER BY (SELECT NULL)) % 100 FROM sys.all_objects a CROSS JOIN sys.all_objects b;\nGO\n"
        + _clr.CreateAssembly + "\nGO\n"
        + $"CREATE FUNCTION dbo.{function}(@x INT) RETURNS TABLE (n INT) AS EXTERNAL NAME ProbeClrTvf.TvfFns.{function};\nGO\n"
        + $"CREATE PROCEDURE dbo.P AS BEGIN SELECT COUNT_BIG(*) FROM dbo.Big AS a JOIN dbo.Big AS b ON a.Id = b.Id + 0 JOIN dbo.{function}(10) f ON f.n = a.Grp OPTION (USE HINT('ENABLE_PARALLEL_PLAN_PREFERENCE')); END\nGO\n";
}
