using System.Globalization;
using System.Xml.Linq;
using SilentScan.Core.Common;
using SilentScan.Core.Predicates;
using SilentScan.Verify.Catalog;
using SilentScan.Verify.Deployment;

namespace SilentScan.Tests.Integration;

[Trait("Category", "Oracle")]
[Trait("Rule", FindingRuleIds.QueryAntiPatternTableVariablePspSkipRuleId)]
public sealed class ParameterSensitiveSkewOracleTests : EngineDivergenceOracleTestBase
{
    public static TheoryData<string, string> Distributions => new()
    {
        { "one-dominant-value", "SELECT CASE WHEN value <= 199996 THEN 1 ELSE value END FROM GENERATE_SERIES(1, 200000)" },
        { "single-value", "SELECT 1 FROM GENERATE_SERIES(1, 200000)" },
        { "even", "SELECT value % 100 FROM GENERATE_SERIES(1, 200000)" },
        { "ratio-just-below-the-threshold", "SELECT CASE WHEN value <= 99999 THEN 1 ELSE 2 END FROM GENERATE_SERIES(1, 100000)" },
        { "ratio-at-the-threshold", "SELECT CASE WHEN value <= 100000 THEN 1 ELSE 2 END FROM GENERATE_SERIES(1, 100001)" },
        { "two-large-values", "SELECT CASE WHEN value <= 150000 THEN 1 WHEN value <= 200000 THEN 2 ELSE value END FROM GENERATE_SERIES(1, 200005)" },
        { "many-medium-values-below-a-thousand", "SELECT CASE WHEN value = 1 THEN 0 WHEN value <= 100001 THEN 1 ELSE 2 + value % 2000 END FROM GENERATE_SERIES(1, 1100001)" },
        { "mostly-null", "SELECT CASE WHEN value <= 199999 THEN NULL ELSE 7 END FROM GENERATE_SERIES(1, 200000)" },
    };

    [Theory]
    [MemberData(nameof(Distributions))]
    public async Task SkewAndBoundaries_MatchTheDispatcher(string name, string values)
    {
        await AssertDispatcherAsync(name, values, legacy: false);
    }

    [Theory]
    [MemberData(nameof(Distributions))]
    public async Task SkewAndBoundaries_UnderTheLegacyEstimator_MatchTheDispatcher(string name, string values)
    {
        await AssertDispatcherAsync(name, values, legacy: true);
    }

    private async Task AssertDispatcherAsync(string name, string values, bool legacy)
    {
        await SeedAsync(values);
        var option = legacy ? " OPTION (USE HINT('FORCE_LEGACY_CARDINALITY_ESTIMATION'))" : string.Empty;
        await ExecuteAsync($"CREATE PROCEDURE dbo.Plain @c INT AS BEGIN SELECT COUNT(*) FROM dbo.Orders WHERE CustomerId = @c{option}; END");

        var dispatched = await DispatcherPredicatesAsync();
        var live = await new LiveCatalogReader(Options.BuildConnectionString(DatabaseName)).ReadAsync();
        var skew = ParameterSensitivePlanEligibility.Skew(live.Find("dbo.Orders")!, "CustomerId", live.IdentifierComparer, legacy ? Knowledge.Yes : Knowledge.No);

        Assert.True((skew.Skewed == Knowledge.Yes) == (dispatched.Count > 0), $"{name}: ratio {skew.Ratio}, dispatcher predicates {dispatched.Count}");
        if (dispatched.Count > 0)
        {
            var (low, high) = Assert.Single(dispatched);
            Assert.NotNull(skew.Boundaries);
            Assert.True(low == skew.Boundaries.Low && high == skew.Boundaries.High, $"{name}: engine {low}/{high}, tool {skew.Boundaries.Low}/{skew.Boundaries.High}");
        }
    }

    [Theory]
    [InlineData("CustomerId = @c OR Id = @b")]
    [InlineData("CustomerId IN (@c, @b)")]
    [InlineData("CustomerId IN (@c)")]
    [InlineData("CustomerId = @c AND Id > @b")]
    [InlineData("NOT (CustomerId = @c)")]
    [InlineData("CustomerId <> @c")]
    public async Task PredicateShapes_AreReportedExactlyWhereTheEngineDispatches(string predicate)
    {
        const string Schema = "CREATE TABLE dbo.Orders (Id INT IDENTITY PRIMARY KEY, CustomerId INT NULL);\nGO\nCREATE TYPE dbo.IdList AS TABLE (Id INT NOT NULL PRIMARY KEY);\nGO\n";
        await SeedAsync("SELECT CASE WHEN value <= 199996 THEN 1 ELSE value END FROM GENERATE_SERIES(1, 200000)");
        await ExecuteAsync($"CREATE PROCEDURE dbo.Plain @c INT, @b INT = 0 AS BEGIN SELECT COUNT(*) FROM dbo.Orders WHERE {predicate}; END");

        var dispatched = await DispatcherPredicatesAsync();
        var live = await new LiveCatalogReader(Options.BuildConnectionString(DatabaseName)).ReadAsync();
        var (result, catalog) = Parse($"{Schema}CREATE PROCEDURE dbo.Reads @c INT, @b INT, @ids dbo.IdList READONLY AS SELECT COUNT(*) FROM dbo.Orders WHERE ({predicate}) AND EXISTS (SELECT 1 FROM @ids);");
        catalog.CompatibilityLevel = live.CompatibilityLevel;
        catalog.IsAutoCreateStatsOn = live.IsAutoCreateStatsOn;
        catalog.AddOrReplace(live.Find("dbo.Orders")!);
        var reported = QueryAntiPatternScanner.Scan(result, catalog).Any(finding => finding.Kind == QueryAntiPatternFindingKind.TableVariablePspSkip);

        Assert.True(reported == dispatched.Count > 0, $"{predicate}: reported {reported}, dispatcher predicates {dispatched.Count}");
    }

    private async Task SeedAsync(string values)
    {
        await ExecuteAsync("ALTER DATABASE CURRENT SET COMPATIBILITY_LEVEL = 160;");
        await ExecuteAsync("ALTER DATABASE CURRENT SET QUERY_STORE = ON (OPERATION_MODE = READ_WRITE, QUERY_CAPTURE_MODE = ALL);");
        await ExecuteAsync("CREATE TABLE dbo.Orders (Id INT IDENTITY PRIMARY KEY, CustomerId INT NULL);");
        await ExecuteAsync($"INSERT dbo.Orders (CustomerId) {values};");
        await ExecuteAsync("CREATE INDEX IX_Customer ON dbo.Orders (CustomerId) WITH (DATA_COMPRESSION = NONE); UPDATE STATISTICS dbo.Orders WITH FULLSCAN;");
    }

    private async Task<List<(double Low, double High)>> DispatcherPredicatesAsync()
    {
        await ExecuteAsync("EXEC dbo.Plain @c = 1;");
        await ExecuteAsync("EXEC sys.sp_query_store_flush_db;");
        var plan = await ScalarAsync<string>("""
            SELECT COALESCE((SELECT TOP (1) p.query_plan FROM sys.query_store_plan p
                JOIN sys.query_store_query q ON q.query_id = p.query_id
                WHERE p.plan_type_desc = N'Dispatcher Plan' AND q.object_id = OBJECT_ID(N'dbo.Plain')), N'');
            """);
        if (string.IsNullOrEmpty(plan))
        {
            return [];
        }

        return XDocument.Parse(plan).Descendants()
            .Where(element => element.Name.LocalName == "ParameterSensitivePredicate")
            .Select(element => (
                double.Parse(element.Attribute("LowBoundary")!.Value, CultureInfo.InvariantCulture),
                double.Parse(element.Attribute("HighBoundary")!.Value, CultureInfo.InvariantCulture)))
            .ToList();
    }
}
