using SilentScan.Tests.Support;

namespace SilentScan.Tests.Integration;

[Trait("Category", "Oracle")]
public sealed class IndexDesignEngineFactOracleTests : OracleTestFixture
{
    protected override string Ddl => """
        CREATE TABLE dbo.ParNo (Id INT PRIMARY KEY);
        CREATE TABLE dbo.ChdNo (Id INT IDENTITY PRIMARY KEY, ParId INT NOT NULL CONSTRAINT FK_ChdNo FOREIGN KEY REFERENCES dbo.ParNo(Id), Pad CHAR(100) DEFAULT 'x');
        CREATE TABLE dbo.ParYes (Id INT PRIMARY KEY);
        CREATE TABLE dbo.ChdYes (Id INT IDENTITY PRIMARY KEY, ParId INT NOT NULL CONSTRAINT FK_ChdYes FOREIGN KEY REFERENCES dbo.ParYes(Id), Pad CHAR(100) DEFAULT 'x');
        INSERT INTO dbo.ParNo SELECT TOP (1000) ROW_NUMBER() OVER (ORDER BY (SELECT NULL)) FROM sys.all_objects a, sys.all_objects b;
        INSERT INTO dbo.ParYes SELECT Id FROM dbo.ParNo;
        INSERT INTO dbo.ChdNo (ParId) SELECT TOP (20000) (ROW_NUMBER() OVER (ORDER BY (SELECT NULL)) % 1000) + 1 FROM sys.all_objects a, sys.all_objects b;
        INSERT INTO dbo.ChdYes (ParId) SELECT ParId FROM dbo.ChdNo;
        CREATE INDEX IX_ChdYes_ParId ON dbo.ChdYes(ParId);
        CREATE TABLE dbo.ParOff (Id INT PRIMARY KEY);
        CREATE TABLE dbo.ChdOff (Id INT IDENTITY PRIMARY KEY, ParId INT NOT NULL CONSTRAINT FK_ChdOff FOREIGN KEY REFERENCES dbo.ParOff(Id), Pad CHAR(100) DEFAULT 'x');
        INSERT INTO dbo.ParOff SELECT Id FROM dbo.ParNo;
        INSERT INTO dbo.ChdOff (ParId) SELECT ParId FROM dbo.ChdNo;
        ALTER TABLE dbo.ChdOff NOCHECK CONSTRAINT FK_ChdOff;
        GO
        CREATE TABLE dbo.Fi (Id INT PRIMARY KEY, Status INT NOT NULL, Other INT NOT NULL, Removed DATETIME NULL);
        INSERT INTO dbo.Fi SELECT TOP (5000) ROW_NUMBER() OVER (ORDER BY (SELECT NULL)), ROW_NUMBER() OVER (ORDER BY (SELECT NULL)) % 10, 1, NULL FROM sys.all_objects a, sys.all_objects b;
        CREATE INDEX IX_Fi_Other ON dbo.Fi(Other) WHERE Status = 1;
        CREATE INDEX IX_Fi_OtherS ON dbo.Fi(Other) INCLUDE (Status) WHERE Status = 1;
        CREATE INDEX IX_Fi_Live ON dbo.Fi(Other) WHERE Removed IS NULL;
        CREATE INDEX IX_Fi_LiveR ON dbo.Fi(Other) INCLUDE (Removed) WHERE Removed IS NULL;
        GO
        CREATE TABLE dbo.Mg (K INT NOT NULL, A INT NOT NULL, B INT NOT NULL, Id INT PRIMARY KEY);
        INSERT INTO dbo.Mg SELECT TOP (5000) ROW_NUMBER() OVER (ORDER BY (SELECT NULL)) % 500, 1, 1, ROW_NUMBER() OVER (ORDER BY (SELECT NULL)) FROM sys.all_objects a, sys.all_objects b;
        CREATE INDEX IX_Mg_A ON dbo.Mg(K) INCLUDE (A);
        CREATE INDEX IX_Mg_B ON dbo.Mg(K) INCLUDE (B);
        CREATE INDEX IX_Mg_Both ON dbo.Mg(K) INCLUDE (A, B);
        GO
        CREATE TABLE dbo.SbWide (K INT NOT NULL, L INT NOT NULL, Id INT PRIMARY KEY);
        INSERT INTO dbo.SbWide SELECT TOP (5000) ROW_NUMBER() OVER (ORDER BY (SELECT NULL)) % 500, 1, ROW_NUMBER() OVER (ORDER BY (SELECT NULL)) FROM sys.all_objects a, sys.all_objects b;
        CREATE INDEX IX_SbWide ON dbo.SbWide(K, L);
        CREATE TABLE dbo.SbScan (K INT NOT NULL, Pad CHAR(400) NOT NULL DEFAULT 'x', Id INT PRIMARY KEY);
        INSERT INTO dbo.SbScan (K, Id) SELECT TOP (5000) ROW_NUMBER() OVER (ORDER BY (SELECT NULL)) % 500, ROW_NUMBER() OVER (ORDER BY (SELECT NULL)) FROM sys.all_objects a, sys.all_objects b;
        CREATE INDEX IX_SbScanNarrow ON dbo.SbScan(K);
        CREATE INDEX IX_SbScanWide ON dbo.SbScan(K, Pad);
        CREATE TABLE dbo.SbTrailing (K INT NOT NULL, L INT NOT NULL, Id INT PRIMARY KEY);
        INSERT INTO dbo.SbTrailing SELECT K, L, Id FROM dbo.SbWide;
        CREATE INDEX IX_SbTrailing ON dbo.SbTrailing(L, K);
        GO
        CREATE TABLE dbo.U (K INT, V INT);
        INSERT INTO dbo.U SELECT TOP (3000) ROW_NUMBER() OVER (ORDER BY (SELECT NULL)) % 2, ROW_NUMBER() OVER (ORDER BY (SELECT NULL)) FROM sys.all_objects a, sys.all_objects b;
        GO
        CREATE TABLE dbo.Hy (Id INT PRIMARY KEY, K INT);
        INSERT INTO dbo.Hy VALUES (1, 1), (2, 2);
        CREATE INDEX IX_Hyp ON dbo.Hy(K) WITH STATISTICS_ONLY = -1;
        CREATE INDEX IX_Real ON dbo.Hy(K, Id);
        GO
        CREATE TABLE dbo.Di (A INT, B INT);
        CREATE INDEX IX_Di ON dbo.Di(A);
        ALTER INDEX IX_Di ON dbo.Di DISABLE;
        GO
        CREATE TABLE dbo.Du (A INT, B INT);
        CREATE INDEX IX_Du1 ON dbo.Du(A);
        CREATE INDEX IX_Du2 ON dbo.Du(A);
        CREATE INDEX IX_Du3 ON dbo.Du(A) WHERE A > 500;
        GO
        CREATE TABLE dbo.Dm (Id INT PRIMARY KEY, A INT NOT NULL, B INT NOT NULL, Z INT NOT NULL);
        INSERT INTO dbo.Dm SELECT TOP (20000) ROW_NUMBER() OVER (ORDER BY (SELECT NULL)), 1, 1, 1 FROM sys.all_objects a, sys.all_objects b;
        CREATE INDEX IX_Dm_Dup1 ON dbo.Dm(A);
        CREATE INDEX IX_Dm_Dup2 ON dbo.Dm(A);
        CREATE INDEX IX_Dm_Sub ON dbo.Dm(A, B);
        GO
        CREATE TABLE dbo.NuClustered (K INT NOT NULL, Id INT NOT NULL);
        CREATE CLUSTERED INDEX CX ON dbo.NuClustered(K);
        CREATE INDEX NX ON dbo.NuClustered(Id);
        CREATE TABLE dbo.UqClustered (K INT NOT NULL, Id INT NOT NULL);
        CREATE UNIQUE CLUSTERED INDEX CX ON dbo.UqClustered(K);
        CREATE INDEX NX ON dbo.UqClustered(Id);
        INSERT INTO dbo.NuClustered SELECT TOP (5000) 1, ROW_NUMBER() OVER (ORDER BY (SELECT NULL)) FROM sys.all_objects a, sys.all_objects b;
        INSERT INTO dbo.UqClustered SELECT TOP (5000) ROW_NUMBER() OVER (ORDER BY (SELECT NULL)), ROW_NUMBER() OVER (ORDER BY (SELECT NULL)) FROM sys.all_objects a, sys.all_objects b;
        GO
        CREATE TABLE dbo.Hp (Id INT, Pad VARCHAR(4000) NULL);
        INSERT INTO dbo.Hp SELECT TOP (200) ROW_NUMBER() OVER (ORDER BY (SELECT NULL)), '' FROM sys.all_objects;
        CREATE NONCLUSTERED INDEX IX_Hp ON dbo.Hp(Id);
        CREATE TABLE dbo.Cl (Id INT PRIMARY KEY, Pad VARCHAR(4000) NULL);
        INSERT INTO dbo.Cl SELECT TOP (200) ROW_NUMBER() OVER (ORDER BY (SELECT NULL)), '' FROM sys.all_objects;
        GO
        CREATE TABLE dbo.PkNonClustered (Id INT NOT NULL, Pad VARCHAR(10), CONSTRAINT PK_PkNonClustered PRIMARY KEY NONCLUSTERED (Id));
        CREATE TABLE dbo.PkClustered (Id INT NOT NULL, Pad VARCHAR(10), CONSTRAINT PK_PkClustered PRIMARY KEY CLUSTERED (Id));
        GO
        CREATE TABLE dbo.IdentityKey (Id INT IDENTITY(1,1) NOT NULL, Pad CHAR(500) NOT NULL DEFAULT 'x', CONSTRAINT PK_IdentityKey PRIMARY KEY CLUSTERED (Id));
        CREATE TABLE dbo.GuidKey (Id UNIQUEIDENTIFIER NOT NULL DEFAULT NEWID(), Pad CHAR(500) NOT NULL DEFAULT 'x', CONSTRAINT PK_GuidKey PRIMARY KEY CLUSTERED (Id));
        DECLARE @i INT = 0;
        WHILE @i < 300
        BEGIN
            INSERT dbo.IdentityKey DEFAULT VALUES;
            INSERT dbo.GuidKey DEFAULT VALUES;
            SET @i += 1;
        END
        GO
        CREATE PARTITION FUNCTION pf(INT) AS RANGE LEFT FOR VALUES (100, 200);
        CREATE PARTITION SCHEME ps AS PARTITION pf ALL TO ([PRIMARY]);
        CREATE TABLE dbo.Pt (Id INT NOT NULL, V INT NOT NULL) ON ps(Id);
        CREATE TABLE dbo.Pstage (Id INT NOT NULL, V INT NOT NULL) ON [PRIMARY];
        ALTER TABLE dbo.Pstage ADD CONSTRAINT CK_stage CHECK (Id <= 100);
        INSERT INTO dbo.Pt VALUES (1, 1);
        CREATE INDEX IX_Pt_V ON dbo.Pt(V) ON [PRIMARY];
        GO
        """;

    private static bool Seeks(System.Xml.Linq.XDocument plan, string table) =>
        ShowPlan.PhysicalOpsOnTable(plan, table).Contains("Index Seek");

    [Fact]
    [Trait("Rule", FindingRuleIds.IndexDesignUnindexedForeignKeyRuleId)]
    public async Task ParentDelete_ScansUnindexedChild_SeeksIndexedChild()
    {
        var unindexed = await PlanInSessionAsync(string.Empty, "DELETE FROM dbo.ParNo WHERE Id = 5;");
        var indexed = await PlanInSessionAsync(string.Empty, "DELETE FROM dbo.ParYes WHERE Id = 5;");

        Assert.Contains("Clustered Index Scan", ShowPlan.PhysicalOpsOnTable(unindexed, "ChdNo"));
        Assert.False(Seeks(unindexed, "ChdNo"));
        Assert.True(Seeks(indexed, "ChdYes"));
        Assert.Contains("IX_ChdYes_ParId", ShowPlan.IndexNames(indexed));
    }

    [Fact]
    [Trait("Rule", FindingRuleIds.IndexDesignUnindexedForeignKeyRuleId)]
    public async Task ParentDelete_DoesNotTouchChildOfDisabledForeignKey_EnabledUnindexedControlScansIt()
    {
        var disabled = await PlanInSessionAsync(string.Empty, "DELETE FROM dbo.ParOff WHERE Id = 5;");
        var enabled = await PlanInSessionAsync(string.Empty, "DELETE FROM dbo.ParNo WHERE Id = 5;");

        Assert.Empty(ShowPlan.PhysicalOpsOnTable(disabled, "ChdOff"));
        Assert.Contains("Clustered Index Scan", ShowPlan.PhysicalOpsOnTable(enabled, "ChdNo"));
    }

    [Fact]
    [Trait("Rule", FindingRuleIds.IndexDesignSubsumedIndexRuleId)]
    public async Task NarrowerIndexStillWinsAScanOverItsKeyOnly_SoItIsRedundantForSeeksNotForScans()
    {
        var seek = await PlanInSessionAsync(string.Empty, "SELECT K FROM dbo.SbScan WHERE K = 7;");
        var scan = await PlanInSessionAsync(string.Empty, "SELECT COUNT(*) FROM dbo.SbScan;");

        Assert.Contains("IX_SbScanNarrow", ShowPlan.IndexNames(scan));
        Assert.DoesNotContain("IX_SbScanWide", ShowPlan.IndexNames(scan));
        Assert.NotEmpty(ShowPlan.IndexNames(seek));
    }

    [Fact]
    [Trait("Rule", FindingRuleIds.IndexDesignSubsumedIndexRuleId)]
    public async Task WiderIndexServesNarrowLeadingKeySeek_TrailingOnlyControlCannotSeek()
    {
        var wide = await PlanInSessionAsync(string.Empty, "SELECT K FROM dbo.SbWide WHERE K = 7;");
        var trailing = await PlanInSessionAsync(string.Empty, "SELECT K FROM dbo.SbTrailing WHERE K = 7;");

        Assert.Contains("IX_SbWide", ShowPlan.IndexNames(wide));
        Assert.True(Seeks(wide, "SbWide"));
        Assert.False(ShowPlan.HasKeyLookup(wide));
        Assert.False(Seeks(trailing, "SbTrailing"));
    }

    [Fact]
    [Trait("Rule", FindingRuleIds.IndexDesignDuplicateIndexRuleId)]
    public async Task DuplicateIndexes_EachReceiveEveryInsert_FilteredControlReceivesFewer()
    {
        await ExecuteAsync("INSERT INTO dbo.Du SELECT TOP (1000) ROW_NUMBER() OVER (ORDER BY (SELECT NULL)), 1 FROM sys.all_objects a, sys.all_objects b;");

        var rows = await RowsAsync("SELECT i.name, SUM(s.leaf_insert_count) FROM sys.dm_db_index_operational_stats(DB_ID(), OBJECT_ID('dbo.Du'), NULL, NULL) s JOIN sys.indexes i ON i.object_id = s.object_id AND i.index_id = s.index_id WHERE i.name LIKE 'IX_Du%' GROUP BY i.name;");

        Assert.Equal(1000L, Convert.ToInt64(rows.Single(r => (string)r[0]! == "IX_Du1")[1], System.Globalization.CultureInfo.InvariantCulture));
        Assert.Equal(1000L, Convert.ToInt64(rows.Single(r => (string)r[0]! == "IX_Du2")[1], System.Globalization.CultureInfo.InvariantCulture));
        Assert.Equal(500L, Convert.ToInt64(rows.Single(r => (string)r[0]! == "IX_Du3")[1], System.Globalization.CultureInfo.InvariantCulture));
    }

    [Theory]
    [InlineData("UPDATE dbo.Dm SET Z = Z + 1 WHERE Id < 15000;", false, false)]
    [InlineData("UPDATE dbo.Dm SET A = A + 1 WHERE Id < 15000;", true, true)]
    [InlineData("UPDATE dbo.Dm SET B = B + 1 WHERE Id < 15000;", true, false)]
    [InlineData("DELETE FROM dbo.Dm WHERE Id < 15000;", true, true)]
    [Trait("Rule", FindingRuleIds.IndexDesignDuplicateIndexRuleId)]
    [Trait("Rule", FindingRuleIds.IndexDesignSubsumedIndexRuleId)]
    public async Task DuplicateAndSubsumedIndexes_AreMaintainedOnlyByStatementsThatTouchTheirColumns(string statement, bool subMaintained, bool duplicatesMaintained)
    {
        var plan = await PlanInSessionAsync(string.Empty, statement);
        var names = ShowPlan.IndexNames(plan);

        Assert.Equal(subMaintained, names.Contains("IX_Dm_Sub"));
        Assert.Equal(duplicatesMaintained, names.Contains("IX_Dm_Dup1") && names.Contains("IX_Dm_Dup2"));
    }

    [Fact]
    [Trait("Rule", FindingRuleIds.IndexDesignDuplicateIndexRuleId)]
    public async Task SameKeyIndexes_ServeAQueryOnlyWhenTheirIncludesCoverIt()
    {
        var covered = await PlanInSessionAsync(string.Empty, "SELECT A FROM dbo.Mg WITH (INDEX(IX_Mg_A)) WHERE K = 7;");
        var uncovered = await PlanInSessionAsync(string.Empty, "SELECT A FROM dbo.Mg WITH (INDEX(IX_Mg_B)) WHERE K = 7;");

        Assert.False(ShowPlan.HasKeyLookup(covered));
        Assert.True(ShowPlan.HasKeyLookup(uncovered));
    }

    [Fact]
    [Trait("Rule", FindingRuleIds.IndexDesignHeapWithNonclusteredIndexesRuleId)]
    public async Task HeapRowsForwardAndChangeLocationWhenRebuilt_ClusteredControlHasNeither()
    {
        await ExecuteAsync("UPDATE dbo.Hp SET Pad = REPLICATE('x', 3000); UPDATE dbo.Cl SET Pad = REPLICATE('x', 3000);");
        var forwarded = await ScalarAsync<long>("SELECT ISNULL(SUM(forwarded_record_count), 0) FROM sys.dm_db_index_physical_stats(DB_ID(), OBJECT_ID('dbo.Hp'), 0, NULL, 'DETAILED');");
        var clusteredForwarded = await ScalarAsync<long>("SELECT ISNULL(SUM(forwarded_record_count), 0) FROM sys.dm_db_index_physical_stats(DB_ID(), OBJECT_ID('dbo.Cl'), 1, NULL, 'DETAILED');");

        const string location = "SELECT sys.fn_PhysLocFormatter(%%physloc%%) FROM dbo.Hp WHERE Id = 150;";
        var before = await ScalarAsync<string>(location);
        await ExecuteAsync("DELETE FROM dbo.Hp WHERE Id <= 100; ALTER TABLE dbo.Hp REBUILD;");
        var after = await ScalarAsync<string>(location);

        Assert.True(forwarded > 0);
        Assert.Equal(0, clusteredForwarded);
        Assert.NotEqual(before, after);
    }

    [Fact]
    [Trait("Rule", FindingRuleIds.IndexDesignRandomClusteredKeyGuidDefaultRuleId)]
    public async Task NewidClusteredKey_PlacesRowsOutOfInsertOrder_IdentityControlDoesNot()
    {
        const string backwardsSql = "SELECT COUNT(*) FROM (SELECT p.page_id, LAG(p.page_id) OVER (ORDER BY Id) AS prev FROM {0} CROSS APPLY sys.fn_PhysLocCracker(%%physloc%%) p) x WHERE prev > page_id;";

        const int stepsBackThatPageAllocationAloneCanCause = 1;

        Assert.True(await ScalarAsync<int>(backwardsSql.Replace("{0}", "dbo.GuidKey", StringComparison.Ordinal)) > stepsBackThatPageAllocationAloneCanCause);
        Assert.InRange(await ScalarAsync<int>(backwardsSql.Replace("{0}", "dbo.IdentityKey", StringComparison.Ordinal)), 0, stepsBackThatPageAllocationAloneCanCause);
    }

    [Fact]
    [Trait("Rule", FindingRuleIds.IndexDesignFilterColumnNotInIndexRuleId)]
    public async Task FilteredIndexWithoutIsNullFilterColumn_NeedsKeyLookupEvenWhenOnlyRestatingTheFilter_IncludeAndEqualityFilterControlsDoNot()
    {
        var missing = await PlanInSessionAsync(string.Empty, "SELECT Other FROM dbo.Fi WITH (INDEX(IX_Fi_Live)) WHERE Removed IS NULL AND Other = 1;");
        var included = await PlanInSessionAsync(string.Empty, "SELECT Other FROM dbo.Fi WITH (INDEX(IX_Fi_LiveR)) WHERE Removed IS NULL AND Other = 1;");
        var equalityFilter = await PlanInSessionAsync(string.Empty, "SELECT Other FROM dbo.Fi WITH (INDEX(IX_Fi_Other)) WHERE Status = 1 AND Other = 1;");

        Assert.True(ShowPlan.HasKeyLookup(missing));
        Assert.False(ShowPlan.HasKeyLookup(included));
        Assert.False(ShowPlan.HasKeyLookup(equalityFilter));
    }

    [Fact]
    [Trait("Rule", FindingRuleIds.IndexDesignDuplicateIndexRuleId)]
    public async Task SameKeyIndexesWithDifferentIncludes_EachCoversOnlyItsOwnQuery_IdenticalDefinitionsControlCoverTheSame()
    {
        var aOnA = await PlanInSessionAsync(string.Empty, "SELECT A FROM dbo.Mg WITH (INDEX(IX_Mg_A)) WHERE K = 7;");
        var aOnB = await PlanInSessionAsync(string.Empty, "SELECT A FROM dbo.Mg WITH (INDEX(IX_Mg_B)) WHERE K = 7;");
        var onDu1 = await PlanInSessionAsync(string.Empty, "SELECT A FROM dbo.Du WITH (INDEX(IX_Du1)) WHERE A = 7;");
        var onDu2 = await PlanInSessionAsync(string.Empty, "SELECT A FROM dbo.Du WITH (INDEX(IX_Du2)) WHERE A = 7;");

        Assert.False(ShowPlan.HasKeyLookup(aOnA));
        Assert.True(ShowPlan.HasKeyLookup(aOnB));
        Assert.False(ShowPlan.HasKeyLookup(onDu1));
        Assert.False(ShowPlan.HasKeyLookup(onDu2));
    }
}
