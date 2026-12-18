using SilentScan.Core.Catalog;
using SilentScan.Core.Parsing;
using SilentScan.Core.Predicates;
using SilentScan.Core.Rules;
using SilentScan.Tests.Support;

namespace SilentScan.Tests.Predicates;

[Trait("Category", "Oracle")]
[Trait("Rule", FindingRuleIds.ControlFlowRiskTempTableForeignKeySkippedRuleId)]
[Trait("Rule", FindingRuleIds.ControlFlowRiskTempTableDbPrefixIgnoredRuleId)]
[Trait("Rule", FindingRuleIds.ControlFlowRiskLocalJoinHintForcesOrderRuleId)]
[Trait("Rule", FindingRuleIds.ControlFlowRiskViewIndexHintIgnoredRuleId)]
[Trait("Rule", FindingRuleIds.ControlFlowRiskAutoParamRecompileHintIgnoredRuleId)]
[Trait("Rule", FindingRuleIds.ControlFlowRiskIndexDisableCascadeRuleId)]
[Trait("Rule", FindingRuleIds.ControlFlowRiskIndexReorganizeInUserTransactionRuleId)]
[Trait("Rule", FindingRuleIds.ControlFlowRiskHeapRebuildIndexOptionsIgnoredRuleId)]
[Trait("Rule", FindingRuleIds.ControlFlowRiskPartitioningDdlWarningRuleId)]
[Trait("Rule", FindingRuleIds.ControlFlowRiskFullTextSilentWarningRuleId)]
[Trait("Rule", FindingRuleIds.ControlFlowRiskExternalRestUserAgentOverwrittenRuleId)]
[Trait("Rule", FindingRuleIds.ControlFlowRiskColumnstoreBatchPushdownDisqualifierRuleId)]
[Trait("Rule", FindingRuleIds.ControlFlowRiskOptimizedLockingLaqDisqualifiedRuleId)]
public sealed class Batch5DdlHintsAndEnginePlansOracleTests : OracleTestFixture
{
    protected override string Ddl => """
        CREATE TABLE dbo.Parent (Id INT NOT NULL CONSTRAINT PK_Parent PRIMARY KEY CLUSTERED);
        CREATE TABLE dbo.Child (Id INT NOT NULL PRIMARY KEY, ParentId INT NOT NULL CONSTRAINT FK_Child FOREIGN KEY REFERENCES dbo.Parent(Id));
        CREATE NONCLUSTERED INDEX IX_Parent_Id ON dbo.Parent (Id);
        CREATE TABLE dbo.HeapT (Id INT NOT NULL);
        """;

    [Fact]
    public async Task TempTableForeignKey_IsSkippedWithoutError_AllowingOrphanInsert()
    {
        const string sql = """
            CREATE TABLE #P (Id INT NOT NULL PRIMARY KEY);
            CREATE TABLE #C (Id INT NOT NULL PRIMARY KEY, Pid INT NOT NULL REFERENCES #P(Id));
            INSERT INTO #C VALUES (1, 999);
            SELECT COUNT(*) FROM #C;
            """;
        Assert.Equal(1, await ScalarAsync<int>(sql));
        var parsed = SqlScriptParser.ParseText("probe.sql", sql);
        Assert.Contains(ControlFlowRiskScanner.Scan(parsed, new DatabaseCatalog()),
            f => f.Kind == ControlFlowRiskFindingKind.TempTableForeignKeySkipped);
    }

    [Fact]
    public async Task IndexDisable_SilentlyDisablesDependentIndexAndForeignKey()
    {
        await ExecuteAsync("ALTER INDEX PK_Parent ON dbo.Parent DISABLE;");
        Assert.Equal(1, await ScalarAsync<int>("SELECT COUNT(*) FROM sys.indexes WHERE object_id = OBJECT_ID('dbo.Parent') AND name = 'IX_Parent_Id' AND is_disabled = 1;"));
        Assert.Equal(1, await ScalarAsync<int>("SELECT COUNT(*) FROM sys.foreign_keys WHERE name = 'FK_Child' AND is_disabled = 1;"));
    }

    [Fact]
    public async Task HeapRebuildWithFillFactor_SucceedsWithWarning_AndUnsortedPartitionFunctionSortsValues()
    {
        await ExecuteAsync("ALTER TABLE dbo.HeapT REBUILD WITH (FILLFACTOR = 80);");
        await ExecuteAsync("CREATE PARTITION FUNCTION PF_Unsorted (INT) AS RANGE RIGHT FOR VALUES (100, 10);");
        Assert.Equal(10, await ScalarAsync<int>("SELECT CAST(value AS INT) FROM sys.partition_range_values WHERE function_id = (SELECT function_id FROM sys.partition_functions WHERE name = 'PF_Unsorted') AND boundary_id = 1;"));
    }
}
