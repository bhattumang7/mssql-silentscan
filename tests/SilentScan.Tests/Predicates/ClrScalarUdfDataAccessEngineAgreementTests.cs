using System.Security.Cryptography;
using Microsoft.SqlServer.TransactSql.ScriptDom;
using SilentScan.Core.Optimizer.Algebrizer;
using SilentScan.Core.Optimizer.Costing;
using SilentScan.Core.Optimizer.Engine.Costing;
using SilentScan.Core.Parsing;
using SilentScan.Core.Rules;
using SilentScan.Tests.Support;
using SilentScan.Verify;
using SilentScan.Verify.Catalog;

namespace SilentScan.Tests.Predicates;

[Trait("Category", "Oracle")]
[Trait("Rule", FindingRuleIds.ScalarUdfProjectionInvocationRuleId)]
[Collection(ClrServerSettings.Collection)]
public abstract class ClrScalarUdfDataAccessEngineAgreementTests : OracleTestFixture
{
    private const string DataAccessReason = "CLRUserDefinedFunctionRequiresDataAccess";

    private const string AssemblyName = "ProbeClr";

    private bool? _clrWasEnabled;

    private bool _trustAdded;

    protected override string Ddl =>
        "CREATE TABLE dbo.Big (Id INT NOT NULL PRIMARY KEY, Grp INT NOT NULL, Pad CHAR(100) NOT NULL DEFAULT 'x');\nGO\n";

    private static byte[] AssemblyBytes { get; } = File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "fixtures", "clr", "ProbeClr.dll"));

    protected override async Task PrepareAsync()
    {
        _clrWasEnabled = await ScalarAsync<int>("SELECT CAST(value_in_use AS INT) FROM sys.configurations WHERE name = N'clr enabled';") == 1;
        await ExecuteAsync("EXEC sys.sp_configure N'clr enabled', 1; RECONFIGURE;");
    }

    protected override async Task SeedAsync()
    {
        await ExecuteAsync("INSERT INTO dbo.Big (Id, Grp) SELECT TOP (60000) ROW_NUMBER() OVER (ORDER BY (SELECT 1)), ROW_NUMBER() OVER (ORDER BY (SELECT 1)) % 100 FROM sys.all_columns AS a CROSS JOIN sys.all_columns AS b;");
        var hash = Convert.ToHexString(SHA512.HashData(AssemblyBytes));
        _trustAdded = await ScalarAsync<int>($"SELECT COUNT(*) FROM sys.trusted_assemblies WHERE hash = 0x{hash};") == 0;
        if (_trustAdded)
        {
            await ExecuteAsync($"EXEC sys.sp_add_trusted_assembly @hash = 0x{hash}, @description = N'{AssemblyName}';");
        }

        await ExecuteAsync($"CREATE ASSEMBLY {AssemblyName} FROM 0x{Convert.ToHexString(AssemblyBytes)} WITH PERMISSION_SET = SAFE;");
        foreach (var function in Functions)
        {
            await ExecuteAsync($"CREATE FUNCTION dbo.{function.Name}(@x INT) RETURNS INT AS EXTERNAL NAME {AssemblyName}.Fns.{function.Name};");
        }
    }

    public override async Task DisposeAsync()
    {
        var hash = Convert.ToHexString(SHA512.HashData(AssemblyBytes));
        try
        {
            if (_trustAdded)
            {
                await ExecuteAsync($"EXEC sys.sp_drop_trusted_assembly @hash = 0x{hash};");
            }

            if (_clrWasEnabled == false)
            {
                await ExecuteAsync("EXEC sys.sp_configure N'clr enabled', 0; RECONFIGURE;");
            }
        }
        finally
        {
            await base.DisposeAsync();
        }
    }

    private static readonly (string Name, bool Serial)[] Functions =
    [
        ("NoAccess", false),
        ("UserRead", true),
        ("SysRead", true),
    ];

    public static TheoryData<string> FunctionNames() => [.. Functions.Select(f => f.Name)];

    private static string Query(string function) =>
        $"SELECT COUNT_BIG(*) FROM dbo.Big AS a JOIN dbo.Big AS b ON a.Id = b.Id + 0 WHERE dbo.{function}(a.Grp) >= 0 OPTION (USE HINT('ENABLE_PARALLEL_PLAN_PREFERENCE'));";

    [Theory]
    [MemberData(nameof(FunctionNames))]
    public async Task CostModelPlansTheQuerySerialExactlyWhereTheEngineDoesBecauseTheClrFunctionHasDataAccess(string function)
    {
        var serial = Functions.Single(f => f.Name == function).Serial;
        var sql = Query(function);

        var plan = await PlanInSessionAsync(string.Empty, sql);
        var reason = plan.Descendants().Where(e => e.Name.LocalName == "QueryPlan").Select(e => (string?)e.Attribute("NonParallelPlanReason")).FirstOrDefault(r => r is not null);
        var parallelOperators = plan.Descendants().Count(e => e.Name.LocalName == "RelOp" && (string?)e.Attribute("PhysicalOp") == "Parallelism");

        var catalog = await new LiveCatalogReader(Options.BuildConnectionString(DatabaseName)).ReadAsync();
        var parsed = SqlScriptParser.ParseText("probe.sql", sql);
        var select = Assert.IsType<SelectStatement>(((TSqlScript)parsed.Fragment!).Batches[0].Statements[0]);
        var bound = SqlAlgebrizer.Bind(select, catalog);
        var ours = EngineCostingPipeline.EvaluateParallelEligibility(bound.Root, catalog, new CostModelContext(4, 5, 1024.0 * 1024.0 * 1024.0, CompatibilityLevel: 160), bound.QueryHints);

        Assert.Equal(serial ? DataAccessReason : null, reason);
        Assert.Equal(serial, parallelOperators == 0);
        Assert.Equal(serial ? EngineNonParallelReason.ClrScalarUdfWithDataAccess : EngineNonParallelReason.None, ours);
    }
}

[Collection(ClrServerSettings.Collection)]
public sealed class ClrScalarUdfDataAccessOnDockerTests : ClrScalarUdfDataAccessEngineAgreementTests
{
}

[Collection(ClrServerSettings.Collection)]
public sealed class ClrScalarUdfDataAccessOnLatestTests : ClrScalarUdfDataAccessEngineAgreementTests
{
    protected override SqlServerOptions Options => SqlServerOptions.LocalDockerLatest;
}
