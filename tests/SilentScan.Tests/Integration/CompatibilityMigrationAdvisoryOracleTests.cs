using System.Xml.Linq;
using SilentScan.Core.Common;
using SilentScan.Core.Predicates;
using SilentScan.Core.Reporting;
using SilentScan.Core.Rules;
using SilentScan.Live;
using SilentScan.Tests.Support;

namespace SilentScan.Tests.Integration;

[Trait("Category", "Oracle")]
public sealed class CompatibilityMigrationAdvisoryOracleTests : EngineDivergenceOracleTestBase
{
    private async Task SeedDatabaseAsync()
    {
        await ExecuteAsync("ALTER DATABASE CURRENT SET COMPATIBILITY_LEVEL = 120;");
        await ExecuteAsync("ALTER DATABASE SCOPED CONFIGURATION SET LEGACY_CARDINALITY_ESTIMATION = ON;");
        await ExecuteAsync("CREATE TABLE dbo.Orders (Id INT NOT NULL PRIMARY KEY, CreatedAt DATETIME NOT NULL);");
        await ExecuteAsync("""
            INSERT INTO dbo.Orders (Id, CreatedAt)
            SELECT TOP (200) ROW_NUMBER() OVER (ORDER BY (SELECT NULL)), '2020-01-01T00:00:00.007'
            FROM sys.all_columns;
            """);
        await ExecuteAsync("""
            CREATE FUNCTION dbo.DoubleIt(@x INT)
            RETURNS INT
            AS
            BEGIN
                RETURN @x * 2;
            END;
            """);
        await ExecuteAsync("""
            CREATE PROCEDURE dbo.HasSilentChange
            AS
            BEGIN
                SELECT CONVERT(INT, '5', NULL) AS A, DATEPART(ms, CreatedAt) AS B
                FROM dbo.Orders;
            END;
            """);
        await ExecuteAsync("""
            CREATE PROCEDURE dbo.HasUnpinnedPerf
            AS
            BEGIN
                DECLARE @t TABLE (Id INT NOT NULL);
                INSERT INTO @t (Id)
                SELECT TOP (100) Id FROM dbo.Orders;
                SELECT COUNT(*), MAX(dbo.DoubleIt(o.Id))
                FROM @t t
                JOIN dbo.Orders o ON o.Id = t.Id;
            END;
            """);
        await ExecuteAsync("""
            CREATE PROCEDURE dbo.HasPinnedPerf
            AS
            BEGIN
                DECLARE @t TABLE (Id INT NOT NULL);
                INSERT INTO @t (Id)
                SELECT TOP (100) Id FROM dbo.Orders;
                SELECT COUNT(*)
                FROM @t t
                JOIN dbo.Orders o ON o.Id = t.Id
                OPTION (USE HINT('QUERY_OPTIMIZER_COMPATIBILITY_LEVEL_120'));
            END;
            """);
        await ExecuteAsync("""
            CREATE PROCEDURE dbo.HasLegacyCePin
            AS
            BEGIN
                SELECT COUNT(*)
                FROM dbo.Orders
                OPTION (USE HINT('FORCE_LEGACY_CARDINALITY_ESTIMATION'));
            END;
            """);
    }

    private static double TableVariableEstimatedRows(IEnumerable<XElement> relOps) =>
        relOps
            .Where(op => op.Elements().SelectMany(e => e.Elements(ShowPlan.Ns + "Object"))
                .Any(o => string.Equals((string?)o.Attribute("Table"), "[@t]", StringComparison.OrdinalIgnoreCase)))
            .Select(ShowPlan.EstimatedRows)
            .First();

    [Fact]
    public async Task MigrationAdvisory_IdentifiesSilentResultChanges_Resolved_BlockedByPin_AndPinnedStatements()
    {
        await SeedDatabaseAsync();

        Assert.Equal(5, await ScalarAsync<int>("SELECT CONVERT(INT, '5', NULL);"));

        var result = await LiveScanRunner.RunAsync(
            Options.BuildConnectionString(DatabaseName),
            migrationTarget: new CompatibilityMigrationTarget(170, LegacyCardinalityEstimation: false));

        var advisory = result.MigrationAdvisory;
        Assert.NotNull(advisory);
        Assert.Equal(120, advisory.CurrentCompatibilityLevel);
        Assert.Equal(170, advisory.TargetCompatibilityLevel);
        Assert.True(advisory.CurrentLegacyCardinalityEstimation);
        Assert.False(advisory.TargetLegacyCardinalityEstimation);

        Assert.Contains(advisory.SilentResultChanges, c =>
            c.RuleId == FindingRuleIds.ConvertNullStyleRuleId && c.SourcePath == "dbo.HasSilentChange");
        Assert.Contains(advisory.SilentResultChanges, c =>
            c.RuleId == FindingRuleIds.DatetimeSubsecondPartRuleId && c.SourcePath == "dbo.HasSilentChange");

        Assert.DoesNotContain(advisory.Resolved, c =>
            c.RuleId is FindingRuleIds.ConvertNullStyleRuleId or FindingRuleIds.DatetimeSubsecondPartRuleId);

        Assert.Contains(advisory.Resolved, c =>
            c.RuleId == FindingRuleIds.QueryAntiPatternTableVariableLowCompatEstimateRuleId
            && c.SourcePath == "dbo.HasUnpinnedPerf");
        Assert.Contains(advisory.Resolved, c =>
            c.RuleId == FindingRuleIds.ScalarUdfProjectionInvocationRuleId
            && c.SourcePath == "dbo.HasUnpinnedPerf");

        Assert.Contains(advisory.BlockedByPin, c =>
            c.RuleId == FindingRuleIds.QueryAntiPatternTableVariableLowCompatEstimateRuleId
            && c.SourcePath == "dbo.HasPinnedPerf");

        Assert.Contains(advisory.PinnedStatements, p =>
            p.SourcePath == "dbo.HasPinnedPerf"
            && p.PinnedLevel == 120
            && p.HintSource == HintSource.Inline
            && p.WillBlockTarget);
        Assert.Contains(advisory.PinnedStatements, p =>
            p.SourcePath == "dbo.HasLegacyCePin"
            && p.PinnedEstimator == CardinalityEstimator.Legacy
            && p.WillBlockTarget);

        await ExecuteAsync("ALTER DATABASE CURRENT SET COMPATIBILITY_LEVEL = 170;");
        await ExecuteAsync("ALTER DATABASE SCOPED CONFIGURATION SET LEGACY_CARDINALITY_ESTIMATION = OFF;");

        Assert.Null(await ScalarAsync<int?>("SELECT CONVERT(INT, '5', NULL);"));

        var unpinnedOps = await ActualRelOpsAsync("EXEC dbo.HasUnpinnedPerf;", "SELECT COUNT(*)");
        var pinnedOps = await ActualRelOpsAsync("EXEC dbo.HasPinnedPerf;", "SELECT COUNT(*)");
        Assert.Equal(100, TableVariableEstimatedRows(unpinnedOps));
        Assert.Equal(1, TableVariableEstimatedRows(pinnedOps));
    }
}
