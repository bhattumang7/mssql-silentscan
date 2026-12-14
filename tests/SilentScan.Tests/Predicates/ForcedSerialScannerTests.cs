using SilentScan.Core.Catalog;
using SilentScan.Core.Parsing;
using SilentScan.Core.Predicates;

namespace SilentScan.Tests.Predicates;

public sealed class ForcedSerialScannerTests
{
    private static IReadOnlyList<ForcedSerialFinding> Scan(string sql)
    {
        var ddl = "CREATE TABLE dbo.T (Id INT NOT NULL, Val INT NULL);";
        var result = SqlScriptParser.ParseText("test.sql", $"{ddl}\nGO\n{sql}");
        Assert.False(result.HasErrors, string.Join("; ", result.Errors.Select(e => e.Message)));

        return ForcedSerialScanner.Scan(result);
    }

    [Theory]
    [InlineData(false, FindingConfidence.High)]
    [InlineData(true, FindingConfidence.Low)]
    public void SessionContextBelowParallelLevel_IsReportedAtLowConfidenceWhenHintSourcesCannotBeRead(bool hintSourcesUnreadable, FindingConfidence expected)
    {
        var result = SqlScriptParser.ParseText(
            "test.sql",
            "CREATE TABLE dbo.T (Id INT NOT NULL, Val INT NULL);\nGO\nSELECT t.Id FROM dbo.T AS t WHERE t.Val = CAST(SESSION_CONTEXT(N'k') AS INT);");
        var catalog = CatalogBuilder.Build([result]);
        catalog.CompatibilityLevel = 120;
        catalog.PlanGuidesUnreadable = hintSourcesUnreadable;

        var finding = Assert.Single(ForcedSerialScanner.Scan(result, null, catalog.CompatibilityLevel, false, catalog));

        Assert.Equal(expected, finding.Confidence);
    }

    [Theory]
    [InlineData("DELETE FROM dbo.T OUTPUT deleted.Id;", "OUTPUT deleted.Id")]
    [InlineData("UPDATE dbo.T SET Val = 1 OUTPUT inserted.Id, inserted.Val;", "OUTPUT inserted.Id, inserted.Val")]
    [InlineData("INSERT INTO dbo.T (Id) OUTPUT inserted.Id VALUES (1);", "OUTPUT inserted.Id")]
    public void OutputWithoutInto_Fires(string statement, string clause)
    {
        var findings = Scan(statement);

        var finding = Assert.Single(findings);
        Assert.Equal(ForcedSerialFindingKind.OutputReturnedToClient, finding.Kind);
        Assert.Equal(clause, finding.DetailText);
    }

    [Fact]
    public void OutputInto_TemporaryTable_NeverFires()
    {
        var findings = Scan("CREATE TABLE #o (Id INT); DELETE FROM dbo.T OUTPUT deleted.Id INTO #o;");

        Assert.Empty(findings);
    }

    [Fact]
    public void DeleteWithoutOutput_NeverFires()
    {
        Assert.Empty(Scan("DELETE FROM dbo.T WHERE Id = 1;"));
    }

    [Fact]
    public void TableVariable_InsertTarget_Fires()
    {
        var findings = Scan("DECLARE @t TABLE (Id INT); INSERT INTO @t (Id) SELECT Id FROM dbo.T;");

        var finding = Assert.Single(findings);
        Assert.Equal(ForcedSerialFindingKind.TableVariableModification, finding.Kind);
        Assert.Equal("@t", finding.DetailText);
    }

    [Fact]
    public void TableVariable_ReturnTableOfMultiStatementFunction_InsertTarget_Fires()
    {
        var findings = Scan("CREATE FUNCTION dbo.F() RETURNS @r TABLE (Id INT) AS BEGIN INSERT INTO @r (Id) SELECT Id FROM dbo.T; RETURN; END");

        var finding = Assert.Single(findings);
        Assert.Equal(ForcedSerialFindingKind.TableVariableModification, finding.Kind);
        Assert.Equal("@r", finding.DetailText);
    }

    [Fact]
    public void TableVariable_UpdateTarget_Fires()
    {
        var findings = Scan("DECLARE @t TABLE (Id INT, Val INT); UPDATE @t SET Val = 1;");

        var finding = Assert.Single(findings);
        Assert.Equal(ForcedSerialFindingKind.TableVariableModification, finding.Kind);
    }

    [Fact]
    public void TableVariable_DeleteTarget_Fires()
    {
        var findings = Scan("DECLARE @t TABLE (Id INT); DELETE FROM @t;");

        Assert.Single(findings);
    }

    [Fact]
    public void TableVariable_OutputIntoTarget_Fires()
    {
        var findings = Scan("DECLARE @out TABLE (Id INT); DELETE FROM dbo.T OUTPUT deleted.Id INTO @out;");

        var finding = Assert.Single(findings);
        Assert.Equal("@out", finding.DetailText);
    }

    [Fact]
    public void TableVariable_OutputIntoRealTable_NeverFires()
    {
        var findings = Scan("CREATE TABLE dbo.Audit (Id INT); DELETE FROM dbo.T OUTPUT deleted.Id INTO dbo.Audit;");

        Assert.Empty(findings);
    }

    [Fact]
    public void TableVariable_ReadOnlyReference_NeverFires()
    {
        var findings = Scan("DECLARE @t TABLE (Id INT); INSERT INTO @t (Id) SELECT Id FROM dbo.T; SELECT Id FROM @t JOIN dbo.T ON @t.Id = dbo.T.Id;");

        Assert.Single(findings);
    }

    [Theory]
    [InlineData("INSERT INTO @t (Id) VALUES (1);")]
    [InlineData("INSERT INTO @t (Id) VALUES (1), (2);")]
    [InlineData("INSERT INTO @t (Id) EXEC dbo.p;")]
    [InlineData("INSERT INTO @t (Id) SELECT 1;")]
    [InlineData("DECLARE @v INT = 1; INSERT INTO @t (Id) SELECT @v;")]
    public void TableVariable_InsertWithoutAnyRowSource_NeverFires(string statement)
    {
        var findings = Scan("CREATE PROCEDURE dbo.p AS SELECT 1 AS Id;\nGO\nDECLARE @t TABLE (Id INT); " + statement);

        Assert.Empty(findings);
    }

    [Theory]
    [InlineData("INSERT INTO @t (Id) SELECT Id FROM dbo.T;")]
    [InlineData("INSERT INTO @t (Id) SELECT (SELECT MAX(Id) FROM dbo.T);")]
    public void TableVariable_InsertWithRealRowSource_Fires(string statement)
    {
        var findings = Scan("DECLARE @t TABLE (Id INT); " + statement);

        Assert.Single(findings);
    }

    [Fact]
    public void TableVariable_ScopedPerBatch_UnrelatedBatchNeverFires()
    {
        var findings = Scan(
            """
            DECLARE @t TABLE (Id INT);
            INSERT INTO @t (Id) SELECT Id FROM dbo.T;
            GO
            DECLARE @t TABLE (Id INT);
            SELECT Id FROM @t;
            """);

        Assert.Single(findings);
    }

    [Fact]
    public void Cursor_FastForward_Fires()
    {
        var findings = Scan("DECLARE c CURSOR FAST_FORWARD FOR SELECT Id FROM dbo.T; OPEN c; CLOSE c; DEALLOCATE c;");

        var finding = Assert.Single(findings);
        Assert.Equal(ForcedSerialFindingKind.FastForwardCursor, finding.Kind);
        Assert.Equal("c", finding.DetailText);
    }

    [Fact]
    public void Cursor_BareForwardOnlyReadOnly_Fires()
    {
        var findings = Scan("DECLARE c CURSOR FORWARD_ONLY READ_ONLY FOR SELECT Id FROM dbo.T; OPEN c; CLOSE c; DEALLOCATE c;");

        Assert.Single(findings);
    }

    [Fact]
    public void Cursor_LocalStaticForwardOnlyReadOnly_NeverFires()
    {
        var findings = Scan("DECLARE c CURSOR LOCAL STATIC FORWARD_ONLY READ_ONLY FOR SELECT Id FROM dbo.T; OPEN c; CLOSE c; DEALLOCATE c;");

        Assert.Empty(findings);
    }

    [Fact]
    public void Cursor_NoOptions_NeverFires()
    {
        var findings = Scan("DECLARE c CURSOR FOR SELECT Id FROM dbo.T; OPEN c; CLOSE c; DEALLOCATE c;");

        Assert.Empty(findings);
    }

    [Theory]
    [InlineData("SELECT name FROM sys.objects")]
    [InlineData("SELECT name FROM dbo.sysobjects")]
    [InlineData("SELECT ROUTINE_NAME FROM INFORMATION_SCHEMA.ROUTINES")]
    [InlineData("SELECT o.name FROM sys.objects o JOIN dbo.T t ON t.Id = o.object_id")]
    public void Cursor_FastForward_OverASystemCatalogView_NeverFires(string query)
    {
        Assert.Empty(Scan($"DECLARE c CURSOR LOCAL FAST_FORWARD FOR {query}; OPEN c; CLOSE c; DEALLOCATE c;"));
    }

    [Fact]
    public void CursorVariable_FastForward_OverASystemCatalogView_NeverFires()
    {
        Assert.Empty(Scan("DECLARE @c CURSOR; SET @c = CURSOR FAST_FORWARD FOR SELECT name FROM sys.tables; OPEN @c; CLOSE @c; DEALLOCATE @c;"));
    }

    [Theory]
    [InlineData("SELECT a FROM @t")]
    [InlineData("SELECT g.a, g.b FROM @t g")]
    [InlineData("SELECT * FROM @t")]
    public void Cursor_FastForward_OverABareTableVariableScan_NeverFires(string query)
    {
        Assert.Empty(Scan($"DECLARE @t TABLE (a INT, b INT); DECLARE c CURSOR LOCAL FAST_FORWARD FOR {query}; OPEN c; CLOSE c; DEALLOCATE c;"));
    }

    [Theory]
    [InlineData("SELECT a FROM @t WHERE b % 7 = 3")]
    [InlineData("SELECT DISTINCT a FROM @t")]
    [InlineData("SELECT a FROM @t ORDER BY b")]
    [InlineData("SELECT b, COUNT(*) FROM @t GROUP BY b")]
    [InlineData("SELECT a FROM @t x JOIN @t y ON x.a = y.b")]
    [InlineData("SELECT a + b FROM @t")]
    [InlineData("SELECT TOP (5) a FROM @t")]
    [InlineData("SELECT Id FROM dbo.T")]
    public void Cursor_FastForward_OverAShapeThatCanGoParallel_Fires(string query)
    {
        var findings = Scan($"DECLARE @t TABLE (a INT, b INT); DECLARE c CURSOR LOCAL FAST_FORWARD FOR {query}; OPEN c; CLOSE c; DEALLOCATE c;");

        Assert.Single(findings);
    }

    [Fact]
    public void Cursor_Dynamic_NeverFires()
    {
        var findings = Scan("DECLARE c CURSOR DYNAMIC FOR SELECT Id FROM dbo.T; OPEN c; CLOSE c; DEALLOCATE c;");

        Assert.Empty(findings);
    }

    [Fact]
    public void CursorVariable_FastForward_Fires()
    {
        var findings = Scan("DECLARE @c CURSOR; SET @c = CURSOR FAST_FORWARD FOR SELECT Id FROM dbo.T; OPEN @c; CLOSE @c; DEALLOCATE @c;");

        var finding = Assert.Single(findings);
        Assert.Equal(ForcedSerialFindingKind.FastForwardCursor, finding.Kind);
        Assert.Equal("@c", finding.DetailText);
    }

    [Theory]
    [InlineData("OBJECT_NAME(Id)")]
    [InlineData("SCHEMA_NAME(Id)")]
    [InlineData("OBJECTPROPERTY(Id, 'IsTable')")]
    [InlineData("COLUMNPROPERTY(Id, 'a', 'AllowsNull')")]
    [InlineData("XACT_STATE()")]
    [InlineData("SCHEMA_ID()")]
    [InlineData("COL_LENGTH('dbo.T', 'Id')")]
    [InlineData("IS_MEMBER('x')")]
    [InlineData("OBJECTPROPERTYEX(Id, 'IsTable')")]
    [InlineData("TYPE_ID('int')")]
    [InlineData("OBJECT_DEFINITION(Id)")]
    [InlineData("COL_NAME(1, 1)")]
    [InlineData("OBJECT_SCHEMA_NAME(1)")]
    [InlineData("IDENT_INCR('dbo.BigTable')")]
    [InlineData("IDENTITYPROPERTY(1, 'IsIdentity')")]
    [InlineData("HAS_PERMS_BY_NAME('dbo.BigTable', 'OBJECT', 'SELECT')")]
    [InlineData("IS_ROLEMEMBER('public')")]
    [InlineData("IS_SRVROLEMEMBER('sysadmin')")]
    [InlineData("PERMISSIONS()")]
    [InlineData("TYPEPROPERTY('int', 'precision')")]
    [InlineData("DATABASE_PRINCIPAL_ID()")]
    [InlineData("FILE_ID('master')")]
    [InlineData("INDEX_COL('dbo.BigTable', 1, 1)")]
    [InlineData("APPLOCK_MODE('public', 'x', 'Session')")]
    [InlineData("APPLOCK_TEST('public', 'x', 'Shared', 'Session')")]
    [InlineData("LOGINPROPERTY('sa', 'IsLocked')")]
    [InlineData("SESSIONPROPERTY('ANSI_NULLS')")]
    [InlineData("CERT_ID('x')")]
    [InlineData("ASYMKEY_ID('x')")]
    [InlineData("KEY_ID('x')")]
    [InlineData("KEY_GUID('x')")]
    [InlineData("CHANGE_TRACKING_CURRENT_VERSION()")]
    [InlineData("HAS_DBACCESS('master')")]
    [InlineData("CERTPROPERTY(1, 'Expiry_Date')")]
    [InlineData("ASYMKEYPROPERTY(1, 'algorithm_desc')")]
    [InlineData("USER_SID(1)")]
    [InlineData("INDEXKEY_PROPERTY(1, 1, 1, 'ColumnId')")]
    [InlineData("CERTENCODED(1)")]
    public void EngineSerializingMetadataFunction_Fires(string call)
    {
        var findings = Scan("SELECT Id FROM dbo.T WHERE " + call + " IS NOT NULL;");

        Assert.Single(findings);
    }

    [Theory]
    [InlineData("DB_ID()")]
    [InlineData("DATEPART(YEAR, GETDATE())")]
    public void ParallelSafeFunction_NeverFires(string call)
    {
        var findings = Scan("SELECT Id FROM dbo.T WHERE " + call + " IS NOT NULL;");

        Assert.Empty(findings);
    }

    [Fact]
    public void Intrinsic_ObjectId_InsideQueryWithFrom_Fires()
    {
        var findings = Scan("SELECT Id FROM dbo.T WHERE OBJECT_ID('dbo.T') IS NOT NULL;");

        var finding = Assert.Single(findings);
        Assert.Equal(ForcedSerialFindingKind.NonParallelizableIntrinsic, finding.Kind);
        Assert.Equal("OBJECT_ID", finding.DetailText);
    }

    [Fact]
    public void Intrinsic_NameReusedBySchemaQualifiedUserFunction_NeverFires()
    {
        var findings = Scan("SELECT Id FROM dbo.T WHERE dbo.OBJECT_ID(Id) IS NOT NULL;");

        Assert.Empty(findings);
    }

    [Fact]
    public void Intrinsic_ErrorNumber_InsideQueryWithFrom_Fires()
    {
        var findings = Scan("SELECT Id, ERROR_NUMBER() FROM dbo.T;");

        Assert.Single(findings);
    }

    [Fact]
    public void Intrinsic_TranCount_InsideQueryWithFrom_Fires()
    {
        var findings = Scan("SELECT Id FROM dbo.T WHERE @@TRANCOUNT > 0;");

        var finding = Assert.Single(findings);
        Assert.Equal("@@TRANCOUNT", finding.DetailText);
    }

    [Theory]
    [InlineData("IF EXISTS (SELECT * FROM sys.objects WHERE object_id = OBJECT_ID(N'dbo.T')) PRINT 'x';")]
    [InlineData("IF EXISTS (SELECT * FROM dbo.sysobjects WHERE id = OBJECT_ID(N'dbo.T')) PRINT 'x';")]
    [InlineData("IF EXISTS (SELECT * FROM tempdb.dbo.sysobjects WHERE id = OBJECT_ID(N'dbo.T')) PRINT 'x';")]
    [InlineData("SELECT t.Id FROM dbo.T t WHERE EXISTS (SELECT 1 FROM sys.tables s WHERE s.object_id = OBJECT_ID(N'dbo.T'));")]
    [InlineData("SELECT c.name FROM INFORMATION_SCHEMA.COLUMNS c WHERE @@TRANCOUNT > 0;")]
    [InlineData("SELECT s.name FROM sys.indexes s WHERE s.object_id = OBJECT_ID(N'dbo.T') AND ERROR_NUMBER() IS NULL;")]
    public void Intrinsic_InQueryThatReadsASystemCatalogView_NeverFires(string statement)
    {
        Assert.Empty(Scan(statement));
    }

    [Fact]
    public void Intrinsic_InQueryOverUserTableAlongsideAnUnrelatedSystemViewStatement_StillFires()
    {
        var findings = Scan("SELECT 1 FROM sys.objects; SELECT Id FROM dbo.T WHERE OBJECT_ID('dbo.T') IS NOT NULL;");

        var finding = Assert.Single(findings);
        Assert.Equal(ForcedSerialFindingKind.NonParallelizableIntrinsic, finding.Kind);
    }

    [Fact]
    public void Intrinsic_NoFromClause_NeverFires()
    {
        var findings = Scan("SELECT OBJECT_ID('dbo.T');");

        Assert.Empty(findings);
    }

    [Fact]
    public void Intrinsic_RowCount_NeverFires()
    {

        var findings = Scan("SELECT Id FROM dbo.T WHERE @@ROWCOUNT > 0;");

        Assert.Empty(findings);
    }

    [Fact]
    public void Intrinsic_ScopeIdentity_NeverFires()
    {
        var findings = Scan("SELECT Id FROM dbo.T WHERE Id = SCOPE_IDENTITY();");

        Assert.Empty(findings);
    }

    [Theory]
    [InlineData("SELECT Id FROM dbo.T WHERE TYPEPROPERTYEX('INT', 'Precision') IS NOT NULL;")]
    [InlineData("SELECT Id FROM dbo.T WHERE HAS_PERMS_BY_ID(1, 'OBJECT', 'SELECT') = 1;")]
    [InlineData("SELECT Id FROM dbo.T WHERE ENGINEEDITION() = 3;")]
    public void Intrinsic_AdditionalNonParallelizableBuiltins_Fire(string sql)
    {
        var findings = Scan(sql);

        Assert.Contains(findings, f => f.Kind == ForcedSerialFindingKind.NonParallelizableIntrinsic);
    }

    [Theory]
    [InlineData("DECLARE c CURSOR LOCAL READ_ONLY FOR SELECT Id FROM dbo.T;", true)]
    [InlineData("DECLARE c CURSOR FOR SELECT Id FROM dbo.T FOR READ ONLY;", true)]
    [InlineData("DECLARE c CURSOR LOCAL SCROLL READ_ONLY FOR SELECT Id FROM dbo.T;", false)]
    [InlineData("DECLARE c INSENSITIVE CURSOR FOR SELECT Id FROM dbo.T FOR READ ONLY;", false)]
    [InlineData("DECLARE c SCROLL CURSOR FOR SELECT Id FROM dbo.T FOR READ ONLY;", false)]
    [InlineData("DECLARE c CURSOR LOCAL STATIC READ_ONLY FOR SELECT Id FROM dbo.T;", false)]
    public void ReadOnlyCursorWithoutAnotherType_IsFastForward(string declaration, bool fires)
    {
        Assert.Equal(fires, Scan(declaration).Any(f => f.Kind == ForcedSerialFindingKind.FastForwardCursor));
    }
}
