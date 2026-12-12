using System.Globalization;
using System.Xml.Linq;
using SilentScan.Core.Catalog;
using SilentScan.Core.Common;
using SilentScan.Core.Optimizer.Algebrizer;
using SilentScan.Core.Optimizer.Cardinality;
using SilentScan.Core.Optimizer.Engine.Cardinality;
using SilentScan.Core.Optimizer.Ir;
using SilentScan.Core.Parsing;
using SilentScan.Core.Rules;
using SilentScan.Tests.Support;
using SilentScan.Verify.Oracle;

namespace SilentScan.Tests.Optimizer;

[Trait("Category", "Oracle")]
[Trait("Rule", FindingRuleIds.VerdictScanForcedRuleId)]
public sealed class UniqueKeyAndParamCeOracleTests : OracleTestFixture
{
    private const string SchemaDdl = """
        CREATE TABLE dbo.CompositeUkProbe
        (
            A INT NOT NULL,
            B INT NOT NULL,
            Bucket INT NOT NULL,
            CONSTRAINT PK_CompositeUkProbe PRIMARY KEY (A, B)
        );
        GO
        """;

    protected override string Ddl => SchemaDdl;

    protected override async Task SeedAsync()
    {
        await ExecuteAsync("""
            ;WITH N AS (
                SELECT TOP (1000) ROW_NUMBER() OVER (ORDER BY (SELECT NULL)) AS n
                FROM sys.all_objects a CROSS JOIN sys.all_objects b
            )
            INSERT INTO dbo.CompositeUkProbe (A, B, Bucket)
            SELECT (n - 1) / 10 + 1, (n - 1) % 10 + 1, (n - 1) % 100
            FROM N;
            UPDATE STATISTICS dbo.CompositeUkProbe WITH FULLSCAN;
            """);
    }

    private static double ExtractEstimatedRows(string planXml)
    {
        var doc = XDocument.Parse(planXml);
        var relOp = doc.Descendants().First(e => e.Name.LocalName == "RelOp");
        return double.Parse(relOp.Attribute("EstimateRows")!.Value, CultureInfo.InvariantCulture);
    }

    [Fact]
    public async Task CompositePrimaryKeyEquality_EstimatesOneRowInSingleTableCeAndOnSqlServer()
    {
        var sql = "SELECT Bucket FROM dbo.CompositeUkProbe WHERE A = 5 AND B = 3;";
        var planXml = await new PlanXmlCapture(Options).CaptureAsync(DatabaseName, sql);
        var engineRows = ExtractEstimatedRows(planXml);
        Assert.Equal(1.0, engineRows, precision: 2);

        var parsedDdl = SqlScriptParser.ParseText("ddl.sql", SchemaDdl);
        var catalog = CatalogBuilder.Build([parsedDdl]);
        var table = catalog.Find("dbo.CompositeUkProbe")! with { RowCount = 1000 };

        var parsedQuery = SqlScriptParser.ParseText("q.sql", sql);
        var select = (Microsoft.SqlServer.TransactSql.ScriptDom.SelectStatement)((Microsoft.SqlServer.TransactSql.ScriptDom.TSqlScript)parsedQuery.Fragment!).Batches[0].Statements[0];
        var bound = SqlAlgebrizer.Bind(select, catalog);
        var normalized = QueryNormalizer.Normalize(bound.Root, bound.ColRefs, catalog);

        var sel = (RelSelect)(normalized is RelProject p ? p.Child : normalized);
        var get = (RelGet)sel.Child;
        var ceOptions = new CardinalityModelOptions(CardinalityEstimator.New, 160, false, FilterCombinationStrategy.ExponentialBackoff, true);
        var baseStats = EngineStatsState.FromTable(table, get.ColumnBindings, bound.ColRefs, catalog, ceOptions);
        var (estRows, _) = SingleTableCeCalculator.EstimateSelect(baseStats, sel.Predicate, bound.ColRefs, ceOptions);
        Assert.Equal(1.0, estRows, precision: 2);
    }

    [Fact]
    public async Task UnsniffedParameterEquality_UsesAllDensityInsteadOfUnknownSelectivity()
    {
        var sql = "DECLARE @b INT = 7; SELECT A FROM dbo.CompositeUkProbe WHERE Bucket = @b;";
        var planXml = await new PlanXmlCapture(Options).CaptureAsync(DatabaseName, sql);
        var engineRows = ExtractEstimatedRows(planXml);
        Assert.InRange(engineRows, 5.0, 25.0);

        var parsedDdl = SqlScriptParser.ParseText("ddl.sql", SchemaDdl);
        var catalog = CatalogBuilder.Build([parsedDdl]);
        var stat = new CatalogStatisticsInfo(
            "StatBucket",
            NoRecompute: false,
            IsAutoCreated: true,
            KeyColumnsRaw: ["Bucket"],
            Properties: new CatalogStatisticsProperties(Rows: 1000, RowsSampled: 1000, Steps: 1, UnfilteredRows: 1000, ModificationCounter: 0),
            HistogramStepsRaw: [new CatalogHistogramStep(99, "99", 990.0, 10.0, 99.0, 10.0)],
            DensityVectorRaw: [new CatalogDensityVectorEntry(["Bucket"], 0.01, 4.0)]);
        var table = catalog.Find("dbo.CompositeUkProbe")! with { RowCount = 1000, Statistics = [stat] };

        var querySql = "SELECT A FROM dbo.CompositeUkProbe WHERE Bucket = @b;";
        var parsedQuery = SqlScriptParser.ParseText("q.sql", querySql);
        var select = (Microsoft.SqlServer.TransactSql.ScriptDom.SelectStatement)((Microsoft.SqlServer.TransactSql.ScriptDom.TSqlScript)parsedQuery.Fragment!).Batches[0].Statements[0];
        var bound = SqlAlgebrizer.Bind(select, catalog);
        var normalized = QueryNormalizer.Normalize(bound.Root, bound.ColRefs, catalog);

        var sel = (RelSelect)(normalized is RelProject p ? p.Child : normalized);
        var get = (RelGet)sel.Child;
        var ceOptions = new CardinalityModelOptions(CardinalityEstimator.New, 160, false, FilterCombinationStrategy.ExponentialBackoff, true);
        var baseStats = EngineStatsState.FromTable(table, get.ColumnBindings, bound.ColRefs, catalog, ceOptions);
        var (estRows, _) = SingleTableCeCalculator.EstimateSelect(baseStats, sel.Predicate, bound.ColRefs, ceOptions);
        Assert.InRange(estRows, 5.0, 25.0);
    }

    [Fact]
    public async Task RegexpLikePredicate_UsesFixedSelectivity_MatchesSqlServer2025()
    {
        var sql2025 = SilentScan.Verify.SqlServerOptions.LocalDockerLatest;
        var provisioner = new SilentScan.Verify.Deployment.DatabaseProvisioner(sql2025);
        var dbName = "SilentScanRegexpCeOracle_" + Guid.NewGuid().ToString("N")[..8];
        await provisioner.CreateFreshAsync(dbName);
        try
        {
            await new SilentScan.Verify.Deployment.ScriptDeployer(sql2025).DeployAsync(
                $"""
                ALTER DATABASE [{dbName}] SET COMPATIBILITY_LEVEL = 170;
                GO
                CREATE TABLE dbo.RegexpSrc (Id INT NOT NULL PRIMARY KEY, Txt VARCHAR(50) NOT NULL);
                GO
                WITH N AS (SELECT TOP (1000) ROW_NUMBER() OVER (ORDER BY (SELECT NULL)) AS n FROM sys.all_objects a CROSS JOIN sys.all_objects b)
                INSERT INTO dbo.RegexpSrc (Id, Txt) SELECT n, CONCAT('val_', n) FROM N;
                UPDATE STATISTICS dbo.RegexpSrc WITH FULLSCAN;
                """,
                dbName);

            const string sql = "SELECT Id FROM dbo.RegexpSrc WHERE REGEXP_LIKE(Txt, 'val_[0-9]+');";
            var planXml = await new PlanXmlCapture(sql2025).CaptureAsync(dbName, sql);
            var engineRows = ExtractEstimatedRows(planXml);
            Assert.InRange(engineRows, 89.0, 91.0);

            var ddl = SqlScriptParser.ParseText("ddl.sql", "CREATE TABLE dbo.RegexpSrc (Id INT NOT NULL PRIMARY KEY, Txt VARCHAR(50) NOT NULL);");
            var catalog = CatalogBuilder.Build([ddl]);
            var table = catalog.Find("dbo.RegexpSrc")! with { RowCount = 1000 };

            var parsedQuery = SqlScriptParser.ParseText("q.sql", sql);
            var select = (Microsoft.SqlServer.TransactSql.ScriptDom.SelectStatement)((Microsoft.SqlServer.TransactSql.ScriptDom.TSqlScript)parsedQuery.Fragment!).Batches[0].Statements[0];
            var bound = SqlAlgebrizer.Bind(select, catalog);
            var normalized = QueryNormalizer.Normalize(bound.Root, bound.ColRefs, catalog);

            var sel = (RelSelect)(normalized is RelProject p ? p.Child : normalized);
            var get = (RelGet)sel.Child;
            var ceOptions = new CardinalityModelOptions(CardinalityEstimator.New, 170, false, FilterCombinationStrategy.ExponentialBackoff, true);
            var baseStats = EngineStatsState.FromTable(table, get.ColumnBindings, bound.ColRefs, catalog, ceOptions);
            var (estRows, _) = SingleTableCeCalculator.EstimateSelect(baseStats, sel.Predicate, bound.ColRefs, ceOptions);
            Assert.InRange(estRows, 89.0, 91.0);
        }
        finally
        {
            await provisioner.DropIfExistsAsync(dbName);
        }
    }
}
