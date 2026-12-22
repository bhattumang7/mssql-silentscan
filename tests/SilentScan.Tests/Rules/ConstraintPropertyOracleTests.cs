using Microsoft.SqlServer.TransactSql.ScriptDom;
using SilentScan.Core.Catalog;
using SilentScan.Core.Optimizer.Algebrizer;
using SilentScan.Core.Optimizer.Ir;
using SilentScan.Core.Parsing;
using SilentScan.Verify;
using SilentScan.Verify.Deployment;
using SilentScan.Verify.Oracle;

namespace SilentScan.Tests.Rules;

[Trait("Category", "Oracle")]
public sealed class ConstraintPropertyOracleTests : IAsyncLifetime
{
    private const string Schema = "CREATE TABLE dbo.T (Id int NOT NULL PRIMARY KEY, A int NULL, B int NULL);";

    private static readonly SqlServerOptions Options = SqlServerOptions.LocalDockerLatest;

    private readonly string _databaseName = $"{nameof(ConstraintPropertyOracleTests)}_{Guid.NewGuid():N}";

    public async Task InitializeAsync() => await new DatabaseProvisioner(Options).CreateFreshAsync(_databaseName);

    public async Task DisposeAsync() => await new DatabaseProvisioner(Options).DropIfExistsAsync(_databaseName);

    [Fact]
    public async Task A_constraint_contradiction_matches_the_constant_scan_of_the_estimated_plan()
    {
        await new ScriptDeployer(Options).DeployAsync(Schema, _databaseName);
        var catalog = CatalogBuilder.Build([SqlScriptParser.ParseText("schema.sql", Schema)]);
        var capture = new PlanXmlCapture(Options);
        string[] predicates =
        [
            "A + 1 > 0 AND A IS NULL",
            "A = B AND (A = 1 OR B = 2) AND A = 5",
            "((A = 1 AND B = 2) OR (A = 3 AND B = 4)) AND A = 5",
            "A = 1 AND A IS NOT DISTINCT FROM 2",
        ];
        var mismatches = new List<string>();
        foreach (var predicate in predicates)
        {
            var query = $"SELECT Id FROM dbo.T WHERE {predicate}";
            var parsed = SqlScriptParser.ParseText("query.sql", query + ";");
            var statement = (SelectStatement)((TSqlScript)parsed.Fragment!).Batches[0].Statements[0];
            var bound = SqlAlgebrizer.Bind(statement, catalog);
            var normalized = QueryNormalizer.Normalize(bound.Root, bound.ColRefs, catalog);
            var tool = LogicalPropertyDeriver.Derive(normalized, bound.ColRefs).MaxCardinality == 0L;
            var plan = await capture.CaptureAsync(_databaseName, query + " OPTION (RECOMPILE);");
            var engine = plan.Contains("PhysicalOp=\"Constant Scan\"", StringComparison.Ordinal);
            if (engine != tool)
            {
                mismatches.Add($"{predicate}: engine {engine}, tool {tool}");
            }
        }

        Assert.True(mismatches.Count == 0, string.Join(Environment.NewLine, mismatches));
    }
}
