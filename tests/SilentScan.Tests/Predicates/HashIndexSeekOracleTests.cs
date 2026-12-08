using System.Xml.Linq;
using SilentScan.Core.Predicates;
using SilentScan.Live;
using SilentScan.Tests.Support;

namespace SilentScan.Tests.Predicates;

[Trait("Category", "Oracle")]
public sealed class HashIndexSeekOracleTests : OracleTestFixture
{
    protected override string Ddl =>
        """
        DECLARE @dataDir NVARCHAR(260) = (
            SELECT LEFT(physical_name, LEN(physical_name) - CHARINDEX('/', REVERSE(physical_name)) + 1)
            FROM sys.master_files WHERE database_id = DB_ID() AND file_id = 1);
        DECLARE @sql NVARCHAR(MAX) = N'
            ALTER DATABASE CURRENT ADD FILEGROUP MemoryOptimizedFg CONTAINS MEMORY_OPTIMIZED_DATA;
            ALTER DATABASE CURRENT ADD FILE (name=''MemoryOptimizedFile'', filename=''' + @dataDir + DB_NAME() + N'_memopt'') TO FILEGROUP MemoryOptimizedFg;';
        EXEC sp_executesql @sql;
        GO
        CREATE TABLE dbo.T (Id INT NOT NULL PRIMARY KEY NONCLUSTERED, A INT NOT NULL, C INT NOT NULL, B INT NOT NULL,
            INDEX IX_AC NONCLUSTERED HASH (A, C) WITH (BUCKET_COUNT = 1024), INDEX IX_B NONCLUSTERED (B))
        WITH (MEMORY_OPTIMIZED = ON, DURABILITY = SCHEMA_ONLY);
        GO
        CREATE PROCEDURE dbo.Partial AS SELECT Id FROM dbo.T WHERE A = 1 AND B + 1 = 2;
        GO
        CREATE PROCEDURE dbo.Whole AS SELECT Id FROM dbo.T WHERE A = 1 AND C = 1 AND B + 1 = 2;
        GO
        CREATE TABLE dbo.H (Id INT NOT NULL PRIMARY KEY NONCLUSTERED, A INT NOT NULL, B INT NOT NULL, C INT NOT NULL,
            INDEX IX_ABC NONCLUSTERED HASH (A, B, C) WITH (BUCKET_COUNT = 1024))
        WITH (MEMORY_OPTIMIZED = ON, DURABILITY = SCHEMA_ONLY);
        GO
        CREATE PROCEDURE dbo.LeadingBound AS SELECT Id FROM dbo.H WHERE A = 1 AND B = 1;
        GO
        CREATE PROCEDURE dbo.LeadingUnbound AS SELECT Id FROM dbo.H WHERE B = 1;
        """;

    [Fact]
    public async Task AHashIndexSeeksOnlyWithEveryKeyBound_SoAPartlyBoundOneDoesNotHideAWrappedColumn()
    {
        var partial = XDocument.Parse(await CaptureActualPlanAsync("SELECT Id, A, B FROM dbo.T WHERE A = 1 AND B + 1 = 2;"));
        var whole = XDocument.Parse(await CaptureActualPlanAsync("SELECT Id, A, B FROM dbo.T WHERE A = 1 AND C = 1 AND B + 1 = 2;"));
        Assert.DoesNotContain("A", ShowPlan.SeekedColumns(partial, "T"));
        Assert.Contains("A", ShowPlan.SeekedColumns(whole, "T"));

        var result = await LiveScanRunner.RunAsync(Options.BuildConnectionString(DatabaseName));
        var flagged = result.Report.FindingsByRuleId.Values.SelectMany(f => f).OfType<SargabilityFinding>()
            .Where(f => f.Kind == SargabilityFindingKind.ColumnArithmetic)
            .Select(f => f.Location.SourcePath)
            .ToList();

        Assert.Equal(["dbo.Partial"], flagged);
    }

    [Fact]
    public async Task APartlyBoundHashKeyIsReportedAsSuchAndNeverAsAMissingLeadingColumn()
    {
        var plan = XDocument.Parse(await CaptureActualPlanAsync("SELECT Id, A, B FROM dbo.H WHERE A = 1 AND B = 1;"));
        Assert.DoesNotContain("A", ShowPlan.SeekedColumns(plan, "H"));

        var result = await LiveScanRunner.RunAsync(Options.BuildConnectionString(DatabaseName));
        var flagged = result.Report.FindingsByRuleId.Values.SelectMany(f => f).OfType<CompositeIndexLeadingColumnFinding>()
            .Select(f => (f.SourcePath, f.RuleId))
            .ToList();

        Assert.Equal(
            [("dbo.LeadingBound", FindingRuleIds.HashIndexKeyPartlyBoundRuleId), ("dbo.LeadingUnbound", FindingRuleIds.HashIndexKeyPartlyBoundRuleId), ("dbo.Partial", FindingRuleIds.HashIndexKeyPartlyBoundRuleId)],
            flagged);
    }
}
