using SilentScan.Core.Catalog;
using SilentScan.Core.Parsing;
using SilentScan.Core.Predicates;

namespace SilentScan.Tests.Predicates;

public sealed class QueryAntiPatternScannerTests
{
    private const string Ddl =
        "CREATE TABLE dbo.Big (Id INT NOT NULL PRIMARY KEY, Col VARCHAR(20) NOT NULL);"
        + "CREATE TABLE dbo.A (Id INT NOT NULL PRIMARY KEY);"
        + "CREATE TABLE dbo.B (Id INT NOT NULL PRIMARY KEY, AId INT NOT NULL);"
        + "CREATE UNIQUE INDEX UX_B_AId ON dbo.B(AId);"
        + "CREATE TABLE dbo.C (Id INT NOT NULL PRIMARY KEY, AId INT NOT NULL);"
        + "CREATE TABLE dbo.H (Id INT NOT NULL, V INT NULL);";

    private static IReadOnlyList<QueryAntiPatternFinding> Scan(string sql, int? compatibilityLevel = null, params string[] disabledScopedConfigurations)
    {
        var result = SqlScriptParser.ParseText("test.sql", $"{Ddl}\nGO\n{sql}");
        Assert.False(result.HasErrors, string.Join("; ", result.Errors.Select(e => e.Message)));

        var catalog = CatalogBuilder.Build([result]);
        catalog.CompatibilityLevel = compatibilityLevel;
        foreach (var name in disabledScopedConfigurations)
        {
            catalog.DisabledScopedConfigurations.Add(name);
        }

        return QueryAntiPatternScanner.Scan(result, catalog);
    }

    [Fact]
    public void TableValuedParameterReadAsTableSource_AtCompat170_FiresTableVariablePspSkip()
    {
        var findings = Scan(
            "CREATE TYPE dbo.IdList AS TABLE (Id INT NOT NULL PRIMARY KEY);\nGO\n"
            + "CREATE PROCEDURE dbo.P @CustomerId INT, @ids dbo.IdList READONLY AS SELECT Id FROM @ids WHERE EXISTS (SELECT 1 FROM dbo.Big WHERE Id = @CustomerId);",
            compatibilityLevel: 170);

        var finding = Assert.Single(findings, f => f.Kind == QueryAntiPatternFindingKind.TableVariablePspSkip);
        Assert.StartsWith("@ids", finding.DetailText);
        Assert.Equal(FindingConfidence.Low, finding.Confidence);
    }

    [Fact]
    public void TableValuedParameterReadAsTableSource_AtCompat170WithParameterSensitivePlanOptimizationDisabled_NeverFiresTableVariablePspSkip()
    {
        var findings = Scan(
            "CREATE TYPE dbo.IdList AS TABLE (Id INT NOT NULL PRIMARY KEY);" + (char)10 + "GO" + (char)10
            + "CREATE PROCEDURE dbo.P @id INT, @ids dbo.IdList READONLY AS SELECT Id FROM @ids WHERE Id = @id;",
            170,
            "PARAMETER_SENSITIVE_PLAN_OPTIMIZATION");

        Assert.DoesNotContain(findings, f => f.Kind == QueryAntiPatternFindingKind.TableVariablePspSkip);
    }

    [Fact]
    public void TableValuedParameterReadAsTableSource_BelowCompat170_NeverFiresTableVariablePspSkip()
    {
        var findings = Scan(
            "CREATE TYPE dbo.IdList AS TABLE (Id INT NOT NULL PRIMARY KEY);\nGO\n"
            + "CREATE PROCEDURE dbo.P @id INT, @ids dbo.IdList READONLY AS SELECT Id FROM @ids WHERE Id = @id;",
            compatibilityLevel: 150);

        Assert.DoesNotContain(findings, f => f.Kind == QueryAntiPatternFindingKind.TableVariablePspSkip);
    }

    [Fact]
    public void TableValuedParameter_DeclaredButNeverReadAsTableSource_NeverFiresTableVariablePspSkip()
    {
        var findings = Scan(
            "CREATE TYPE dbo.IdList AS TABLE (Id INT NOT NULL PRIMARY KEY);\nGO\n"
            + "CREATE PROCEDURE dbo.P @ids dbo.IdList READONLY AS SELECT 1;",
            compatibilityLevel: 170);

        Assert.DoesNotContain(findings, f => f.Kind == QueryAntiPatternFindingKind.TableVariablePspSkip);
    }

    [Fact]
    public void TableValuedParameter_ReadInOneStatementOnly_OnlyFiresForTheStatementThatReadsIt()
    {
        var findings = Scan(
            "CREATE TYPE dbo.IdList AS TABLE (Id INT NOT NULL PRIMARY KEY);\nGO\n"
            + "CREATE PROCEDURE dbo.P @CustomerId INT, @ids dbo.IdList READONLY AS "
            + "SELECT i.Id FROM @ids i JOIN dbo.Big b ON b.Id = i.Id WHERE b.Id = @CustomerId; "
            + "SELECT Id FROM dbo.Big WHERE Id = @CustomerId;",
            compatibilityLevel: 170);

        var finding = Assert.Single(findings, f => f.Kind == QueryAntiPatternFindingKind.TableVariablePspSkip);
        Assert.StartsWith("@ids", finding.DetailText);
    }

    [Fact]
    public void TableVariableAsJoinSource_BelowCompat150_Fires()
    {
        var findings = Scan(
            "DECLARE @t TABLE (Id INT); INSERT INTO @t SELECT Id FROM dbo.Big; "
            + "SELECT b.Id FROM dbo.Big b JOIN @t t ON b.Id = t.Id;",
            compatibilityLevel: 130);

        var finding = Assert.Single(findings, f => f.Kind == QueryAntiPatternFindingKind.TableVariableLowCompatEstimate);
        Assert.Equal(FindingConfidence.High, finding.Confidence);
    }

    [Fact]
    public void TableVariableAsJoinSource_AtCompat160WithDeferredCompilationDisabled_FiresLowCompatKind()
    {
        var findings = Scan(
            "DECLARE @t TABLE (Id INT); INSERT INTO @t SELECT Id FROM dbo.Big; "
            + "SELECT b.Id FROM dbo.Big b JOIN @t t ON b.Id = t.Id;",
            160,
            "DEFERRED_COMPILATION_TV");

        Assert.Single(findings, f => f.Kind == QueryAntiPatternFindingKind.TableVariableLowCompatEstimate);
    }

    [Fact]
    public void TableVariableAsJoinSource_AtCompat160WithDeferredCompilationEnabled_NeverFiresLowCompatKind()
    {
        var findings = Scan(
            "DECLARE @t TABLE (Id INT); INSERT INTO @t SELECT Id FROM dbo.Big; "
            + "SELECT b.Id FROM dbo.Big b JOIN @t t ON b.Id = t.Id;",
            160);

        Assert.DoesNotContain(findings, f => f.Kind == QueryAntiPatternFindingKind.TableVariableLowCompatEstimate);
    }

    [Theory]
    [InlineData("SELECT Id FROM @t;")]
    [InlineData("SELECT COUNT(*) FROM @t;")]
    [InlineData("SELECT Id FROM @t ORDER BY Id;")]
    [InlineData("SELECT TOP (10) Id FROM @t WHERE Id > 5 ORDER BY Id;")]
    [InlineData("INSERT INTO dbo.Big (Id, Col) SELECT Id, 'x' FROM @t;")]
    [InlineData("IF EXISTS (SELECT 1 FROM @t) SELECT 1;")]
    [InlineData("DECLARE @c INT = (SELECT COUNT(*) FROM @t);")]
    public void TableVariableAsOnlyRowSource_BelowCompat150_NeverFiresLowCompatKind(string statement)
    {
        var findings = Scan($"DECLARE @t TABLE (Id INT); INSERT INTO @t SELECT Id FROM dbo.Big; {statement}", compatibilityLevel: 130);

        Assert.DoesNotContain(findings, f => f.Kind == QueryAntiPatternFindingKind.TableVariableLowCompatEstimate);
    }

    [Theory]
    [InlineData("SELECT Id, COUNT(*) FROM @t GROUP BY Id;")]
    [InlineData("SELECT DISTINCT Id FROM @t;")]
    [InlineData("SELECT b.Id FROM dbo.Big b WHERE b.Id IN (SELECT Id FROM @t);")]
    [InlineData("SELECT b.Id FROM dbo.Big b WHERE EXISTS (SELECT 1 FROM @t t WHERE t.Id = b.Id);")]
    [InlineData("SELECT t.Id FROM @t t, dbo.Big b WHERE t.Id = b.Id;")]
    [InlineData("UPDATE b SET Col = 'y' FROM dbo.Big b JOIN @t t ON b.Id = t.Id;")]
    [InlineData("IF EXISTS (SELECT 1 FROM dbo.Big b JOIN @t t ON b.Id = t.Id) SELECT 1;")]
    public void TableVariableWhereOneRowEstimateChangesThePlan_BelowCompat150_FiresLowCompatKind(string statement)
    {
        var findings = Scan($"DECLARE @t TABLE (Id INT); INSERT INTO @t SELECT Id FROM dbo.Big; {statement}", compatibilityLevel: 130);

        Assert.Single(findings, f => f.Kind == QueryAntiPatternFindingKind.TableVariableLowCompatEstimate);
    }

    [Fact]
    public void TableVariableJoinedToItself_BelowCompat150_FiresLowCompatKind()
    {
        var findings = Scan(
            "DECLARE @t TABLE (Id INT); INSERT INTO @t SELECT Id FROM dbo.Big; SELECT t.Id FROM @t t JOIN @t u ON t.Id = u.Id;",
            compatibilityLevel: 130);

        Assert.Contains(findings, f => f.Kind == QueryAntiPatternFindingKind.TableVariableLowCompatEstimate);
    }

    [Theory]
    [InlineData("SELECT b.Id FROM dbo.Big b JOIN @t t ON b.Id = t.Id OPTION (RECOMPILE);")]
    [InlineData("SELECT Id FROM @t OPTION (RECOMPILE);")]
    [InlineData("INSERT INTO dbo.Big SELECT Id FROM @t OPTION (MAXDOP 1, RECOMPILE);")]
    [InlineData("UPDATE b SET Id = Id FROM dbo.Big b JOIN @t t ON b.Id = t.Id OPTION (RECOMPILE);")]
    [InlineData("DELETE b FROM dbo.Big b JOIN @t t ON b.Id = t.Id OPTION (RECOMPILE);")]
    public void TableVariableInStatementWithOptionRecompile_BelowCompat150_NeverFiresLowCompatKind(string statement)
    {
        var findings = Scan($"DECLARE @t TABLE (Id INT); INSERT INTO @t SELECT Id FROM dbo.Big; {statement}", compatibilityLevel: 130);

        Assert.DoesNotContain(findings, f => f.Kind == QueryAntiPatternFindingKind.TableVariableLowCompatEstimate);
    }

    [Fact]
    public void TableVariableInStatementWithoutOptionRecompile_NextToOneWithIt_StillFires()
    {
        var findings = Scan(
            "DECLARE @t TABLE (Id INT); INSERT INTO @t SELECT Id FROM dbo.Big; "
            + "SELECT b.Id FROM dbo.Big b JOIN @t t ON b.Id = t.Id OPTION (RECOMPILE); SELECT b.Id FROM dbo.Big b JOIN @t t ON b.Id = t.Id;",
            compatibilityLevel: 130);

        Assert.Single(findings, f => f.Kind == QueryAntiPatternFindingKind.TableVariableLowCompatEstimate);
    }

    [Fact]
    public void TableVariableAsJoinSource_AtCompat150_NeverFiresLowCompatKind()
    {
        var findings = Scan(
            "DECLARE @t TABLE (Id INT); INSERT INTO @t SELECT Id FROM dbo.Big; "
            + "SELECT b.Id FROM dbo.Big b JOIN @t t ON b.Id = t.Id;",
            compatibilityLevel: 150);

        Assert.DoesNotContain(findings, f => f.Kind == QueryAntiPatternFindingKind.TableVariableLowCompatEstimate);
    }

    [Fact]
    public void TableVariableAsJoinSource_UnknownCompat_NeverFiresLowCompatKind()
    {
        var findings = Scan(
            "DECLARE @t TABLE (Id INT); INSERT INTO @t SELECT Id FROM dbo.Big; "
            + "SELECT b.Id FROM dbo.Big b JOIN @t t ON b.Id = t.Id;");

        Assert.DoesNotContain(findings, f => f.Kind == QueryAntiPatternFindingKind.TableVariableLowCompatEstimate);
    }

    [Fact]
    public void TableVariableReadAndWrittenInSameLoop_UnknownCompat_Fires()
    {
        var findings = Scan(
            "DECLARE @t TABLE (Id INT); DECLARE @i INT = 0; DECLARE @c INT; "
            + "WHILE @i < 5 BEGIN "
            + "INSERT INTO @t SELECT Id FROM dbo.Big WHERE Id = @i; "
            + "SELECT @c = COUNT(Id) FROM @t; "
            + "SET @i = @i + 1; END;");

        var finding = Assert.Single(findings, f => f.Kind == QueryAntiPatternFindingKind.TableVariableStaleEstimateInLoop);
        Assert.Equal(FindingConfidence.Medium, finding.Confidence);
    }

    [Fact]
    public void TableVariableReadInLoopByAStatementWithOptionRecompile_NeverFiresStaleEstimate()
    {
        var findings = Scan(
            "DECLARE @t TABLE (Id INT); DECLARE @i INT = 0; DECLARE @c INT; "
            + "WHILE @i < 5 BEGIN "
            + "INSERT INTO @t SELECT Id FROM dbo.Big WHERE Id = @i; "
            + "SELECT @c = COUNT(Id) FROM @t OPTION (RECOMPILE); "
            + "SET @i = @i + 1; END;");

        Assert.DoesNotContain(findings, f => f.Kind == QueryAntiPatternFindingKind.TableVariableStaleEstimateInLoop);
    }

    [Fact]
    public void TableVariableReadInLoopWithOptionRecompileOnlyOnAnotherStatement_StillFiresStaleEstimate()
    {
        var findings = Scan(
            "DECLARE @t TABLE (Id INT); DECLARE @i INT = 0; DECLARE @c INT; "
            + "WHILE @i < 5 BEGIN "
            + "INSERT INTO @t SELECT Id FROM dbo.Big WHERE Id = @i OPTION (RECOMPILE); "
            + "SELECT @c = COUNT(Id) FROM @t; "
            + "SET @i = @i + 1; END;");

        Assert.Single(findings, f => f.Kind == QueryAntiPatternFindingKind.TableVariableStaleEstimateInLoop);
    }

    [Fact]
    public void TableVariableReadOnlyNoWriteInLoop_NeverFires()
    {
        var findings = Scan(
            "DECLARE @t TABLE (Id INT); INSERT INTO @t SELECT Id FROM dbo.Big; "
            + "DECLARE @i INT = 0; DECLARE @c INT; "
            + "WHILE @i < 5 BEGIN SELECT @c = COUNT(Id) FROM @t; SET @i = @i + 1; END;");

        Assert.DoesNotContain(findings, f => f.Kind == QueryAntiPatternFindingKind.TableVariableStaleEstimateInLoop);
    }

    [Fact]
    public void TableVariableReadAndWrittenInSameLoop_BelowCompat150_ReportsOnlyLowCompatKind()
    {

        var findings = Scan(
            "DECLARE @t TABLE (Id INT); DECLARE @i INT = 0; DECLARE @c INT; "
            + "WHILE @i < 5 BEGIN "
            + "INSERT INTO @t SELECT Id FROM dbo.Big WHERE Id = @i; "
            + "SELECT @c = COUNT(Id) FROM @t; "
            + "SET @i = @i + 1; END;",
            compatibilityLevel: 130);

        Assert.DoesNotContain(findings, f => f.Kind == QueryAntiPatternFindingKind.TableVariableStaleEstimateInLoop);
    }

    [Fact]
    public void WhileLoopUpdateKeyedToLoopVariable_Fires()
    {
        var findings = Scan(
            "DECLARE @i INT = 0; "
            + "WHILE @i < 100 BEGIN "
            + "UPDATE dbo.Big SET Col = 'x' WHERE Id = @i; "
            + "SET @i = @i + 1; END;");

        var finding = Assert.Single(findings, f => f.Kind == QueryAntiPatternFindingKind.RbarSingleRowLoopDml);
        Assert.Contains("Id", finding.DetailText);
    }

    [Fact]
    public void WhileLoopDeleteKeyedToCursorFetchedVariable_Fires()
    {
        var findings = Scan(
            "DECLARE @id INT; DECLARE cur CURSOR LOCAL FOR SELECT Id FROM dbo.Big; "
            + "OPEN cur; FETCH NEXT FROM cur INTO @id; "
            + "WHILE @@FETCH_STATUS = 0 BEGIN "
            + "DELETE FROM dbo.Big WHERE Id = @id; "
            + "FETCH NEXT FROM cur INTO @id; END; "
            + "CLOSE cur; DEALLOCATE cur;");

        Assert.Single(findings, f => f.Kind == QueryAntiPatternFindingKind.RbarSingleRowLoopDml);
    }

    [Fact]
    public void WhileLoopUpdateWithParenthesizedKeyEquality_Fires()
    {
        var findings = Scan(
            "DECLARE @i INT = 0; "
            + "WHILE @i < 100 BEGIN "
            + "UPDATE dbo.Big SET Col = 'x' WHERE (Id = @i); "
            + "SET @i = @i + 1; END;");

        var finding = Assert.Single(findings, f => f.Kind == QueryAntiPatternFindingKind.RbarSingleRowLoopDml);
        Assert.Contains("Id", finding.DetailText);
    }

    [Theory]
    [InlineData("UPDATE dbo.C SET AId = 0 WHERE AId = @i;", false)]
    [InlineData("UPDATE dbo.H SET V = 0 WHERE Id = @i;", false)]
    [InlineData("DELETE FROM dbo.C WHERE AId = @i;", false)]
    [InlineData("UPDATE dbo.C SET AId = 0 WHERE Id = @i;", true)]
    [InlineData("UPDATE dbo.B SET Id = Id WHERE AId = @i;", true)]
    public void WhileLoopDmlKeyedToLoopVariable_FiresOnlyWhenTheColumnIdentifiesOneRow(string dml, bool fires)
    {
        var findings = Scan(
            "DECLARE @i INT = 0; "
            + "WHILE @i < 100 BEGIN "
            + dml
            + " SET @i = @i + 1; END;");

        Assert.Equal(fires, findings.Any(f => f.Kind == QueryAntiPatternFindingKind.RbarSingleRowLoopDml));
    }

    [Fact]
    public void WhileLoopUpdateWithCompositePredicate_NeverFires()
    {
        var findings = Scan(
            "DECLARE @i INT = 0; "
            + "WHILE @i < 100 BEGIN "
            + "UPDATE dbo.Big SET Col = 'x' WHERE Id = @i AND Col > 'y'; "
            + "SET @i = @i + 1; END;");

        Assert.DoesNotContain(findings, f => f.Kind == QueryAntiPatternFindingKind.RbarSingleRowLoopDml);
    }

    [Fact]
    public void UpdateOutsideAnyLoop_NeverFires()
    {
        var findings = Scan("DECLARE @i INT = 1; UPDATE dbo.Big SET Col = 'x' WHERE Id = @i;");

        Assert.DoesNotContain(findings, f => f.Kind == QueryAntiPatternFindingKind.RbarSingleRowLoopDml);
    }

    [Fact]
    public void CountStarAssignedThenComparedToZeroInNextStatement_Fires()
    {
        var findings = Scan(
            "DECLARE @cnt INT; SELECT @cnt = COUNT(*) FROM dbo.Big WHERE Col = 'x'; IF @cnt > 0 SELECT 1;");

        var finding = Assert.Single(findings, f => f.Kind == QueryAntiPatternFindingKind.CountStarVariableExistenceCheck);
        Assert.Equal(FindingConfidence.High, finding.Confidence);
    }

    [Theory]
    [InlineData("SELECT @cnt = COUNT(*) FROM dbo.Big WHERE Id = 5;")]
    [InlineData("SELECT @cnt = COUNT(*) FROM dbo.Big WHERE Id = 5 AND Col = 'x';")]
    [InlineData("SELECT @cnt = COUNT(*) FROM dbo.B WHERE AId = 7;")]
    public void CountStarOverAKeyPinnedSingleRowLookup_NeverFires(string assignment)
    {
        var findings = Scan($"DECLARE @cnt INT; {assignment} IF @cnt > 0 SELECT 1;");

        Assert.DoesNotContain(findings, f => f.Kind == QueryAntiPatternFindingKind.CountStarVariableExistenceCheck);
    }

    [Theory]
    [InlineData("SELECT @cnt = COUNT(*) FROM dbo.Big WHERE Id > 5;")]
    [InlineData("SELECT @cnt = COUNT(*) FROM dbo.Big WHERE Col = 'x';")]
    [InlineData("SELECT @cnt = COUNT(*) FROM dbo.Big WHERE Id = 5 OR Id = 6;")]
    public void CountStarOverARangeOrNonKeyLookup_StillFires(string assignment)
    {
        var findings = Scan($"DECLARE @cnt INT; {assignment} IF @cnt > 0 SELECT 1;");

        Assert.Single(findings, f => f.Kind == QueryAntiPatternFindingKind.CountStarVariableExistenceCheck);
    }

    [Theory]
    [InlineData("IF @cnt >= 1 SELECT 1;")]
    [InlineData("IF @cnt = 0 SELECT 1;")]
    [InlineData("IF @cnt <> 0 SELECT 1;")]
    [InlineData("IF 0 = @cnt SELECT 1;")]
    [InlineData("IF 0 < @cnt SELECT 1;")]
    public void CountStarAssignedThenComparedToZero_VariousForms_Fire(string ifStatement)
    {
        var findings = Scan($"DECLARE @cnt INT; SELECT @cnt = COUNT(*) FROM dbo.Big; {ifStatement}");

        Assert.Single(findings, f => f.Kind == QueryAntiPatternFindingKind.CountStarVariableExistenceCheck);
    }

    [Fact]
    public void InlineCountStarScalarSubquery_NeverFires()
    {

        var findings = Scan("IF (SELECT COUNT(*) FROM dbo.Big WHERE Col = 'x') > 0 SELECT 1;");

        Assert.DoesNotContain(findings, f => f.Kind == QueryAntiPatternFindingKind.CountStarVariableExistenceCheck);
    }

    [Fact]
    public void CountStarAssignedButNotComparedInVeryNextStatement_NeverFires()
    {
        var findings = Scan(
            "DECLARE @cnt INT; SELECT @cnt = COUNT(*) FROM dbo.Big; PRINT 'x'; IF @cnt > 0 SELECT 1;");

        Assert.DoesNotContain(findings, f => f.Kind == QueryAntiPatternFindingKind.CountStarVariableExistenceCheck);
    }

    [Fact]
    public void CountStarAssignedThenUsedForItsMagnitude_NeverFires()
    {
        var findings = Scan(
            "DECLARE @cnt INT; SELECT @cnt = COUNT(*) FROM dbo.Big; PRINT @cnt;");

        Assert.DoesNotContain(findings, f => f.Kind == QueryAntiPatternFindingKind.CountStarVariableExistenceCheck);
    }

    [Fact]
    public void SelectDistinctJoinOnNonUniqueColumn_Fires()
    {
        var findings = Scan("SELECT DISTINCT a.Id FROM dbo.A a JOIN dbo.C c ON a.Id = c.AId;");

        var finding = Assert.Single(findings, f => f.Kind == QueryAntiPatternFindingKind.DistinctMaskingJoinFanout);
        Assert.Equal(FindingConfidence.Medium, finding.Confidence);
    }

    private static readonly string KindedTable =
        "CREATE TABLE dbo.D (Id INT NOT NULL PRIMARY KEY, AId INT NOT NULL, Kind INT NOT NULL);"
        + (char)10 + "CREATE UNIQUE INDEX UX_D_AId_Kind ON dbo.D(AId, Kind);" + (char)10 + "GO" + (char)10;

    [Theory]
    [InlineData("WHERE d.Kind = 1", false)]
    [InlineData("WHERE 1 = d.Kind", false)]
    [InlineData("WHERE d.Kind = 1 AND a.Id > 5", false)]
    [InlineData("WHERE d.Kind > 1", true)]
    [InlineData("WHERE d.Kind = 1 OR d.Kind = 2", true)]
    [InlineData("WHERE d.Kind = a.Id", true)]
    [InlineData("", true)]
    public void SelectDistinctJoinOnPartOfAUniqueKey_FiresUnlessTheWhereClausePinsTheRest(string where, bool fires)
    {
        var findings = Scan(KindedTable + $"SELECT DISTINCT a.Id FROM dbo.A a JOIN dbo.D d ON a.Id = d.AId {where};");

        Assert.Equal(fires, findings.Any(f => f.Kind == QueryAntiPatternFindingKind.DistinctMaskingJoinFanout));
    }

    [Fact]
    public void SelectDistinctJoinOnUniqueIndexedColumn_NeverFires()
    {
        var findings = Scan("SELECT DISTINCT a.Id FROM dbo.A a JOIN dbo.B b ON a.Id = b.AId;");

        Assert.DoesNotContain(findings, f => f.Kind == QueryAntiPatternFindingKind.DistinctMaskingJoinFanout);
    }

    [Fact]
    public void PlainSelectJoinOnNonUniqueColumn_NoDistinct_NeverFires()
    {
        var findings = Scan("SELECT a.Id FROM dbo.A a JOIN dbo.C c ON a.Id = c.AId;");

        Assert.DoesNotContain(findings, f => f.Kind == QueryAntiPatternFindingKind.DistinctMaskingJoinFanout);
    }

    [Fact]
    public void SelectDistinctJoinOnNonUniqueColumn_WhereClauseUnsatisfiable_NeverFires()
    {
        var findings = Scan("SELECT DISTINCT a.Id FROM dbo.A a JOIN dbo.C c ON a.Id = c.AId WHERE a.Id = 1 AND a.Id = 2;");

        Assert.DoesNotContain(findings, f => f.Kind == QueryAntiPatternFindingKind.DistinctMaskingJoinFanout);
    }

    [Fact]
    public void SelectDistinctJoinOnNonUniqueColumn_InsideCorrelatedExists_ControlStillFires()
    {
        var findings = Scan(
            "CREATE TABLE dbo.OuterTagged (Id INT NOT NULL, Tag VARCHAR(20) COLLATE Latin1_General_CS_AS NOT NULL);\nGO\n"
            + "SELECT 1 FROM dbo.OuterTagged outerA WHERE EXISTS ("
            + "SELECT DISTINCT a.Id FROM dbo.A a JOIN dbo.C c ON a.Id = c.AId WHERE outerA.Tag = 'ABC');");

        Assert.Single(findings, f => f.Kind == QueryAntiPatternFindingKind.DistinctMaskingJoinFanout);
    }

    [Fact]
    public void SelectDistinctJoinOnNonUniqueColumn_UnsatisfiableViaOuterAliasCaseSensitiveColumn_InsideCorrelatedExists_NeverFires()
    {
        var findings = Scan(
            "CREATE TABLE dbo.OuterTagged (Id INT NOT NULL, Tag VARCHAR(20) COLLATE Latin1_General_CS_AS NOT NULL);\nGO\n"
            + "SELECT 1 FROM dbo.OuterTagged outerA WHERE EXISTS ("
            + "SELECT DISTINCT a.Id FROM dbo.A a JOIN dbo.C c ON a.Id = c.AId WHERE outerA.Tag = 'ABC' AND outerA.Tag = 'abc');");

        Assert.DoesNotContain(findings, f => f.Kind == QueryAntiPatternFindingKind.DistinctMaskingJoinFanout);
    }

    [Fact]
    public void UnqualifiedTableReferenceResolvingToRealTable_Fires()
    {
        var findings = Scan("SELECT Id FROM Big WHERE Id = 1;");

        var finding = Assert.Single(findings, f => f.Kind == QueryAntiPatternFindingKind.UnqualifiedTableReference);
        Assert.Equal(FindingConfidence.Medium, finding.Confidence);
    }

    [Theory]
    [InlineData("CREATE PROCEDURE dbo.P AS SELECT Id FROM Big WHERE Id = 1;")]
    [InlineData("CREATE FUNCTION dbo.F() RETURNS TABLE AS RETURN (SELECT Id FROM Big);")]
    [InlineData("CREATE VIEW dbo.V AS SELECT Id FROM Big;")]
    [InlineData("CREATE TRIGGER dbo.T ON dbo.A AFTER INSERT AS SELECT Id FROM Big;")]
    public void UnqualifiedTableReferenceInsideModuleBody_NeverFires(string sql)
    {
        var findings = Scan(sql);

        Assert.DoesNotContain(findings, f => f.Kind == QueryAntiPatternFindingKind.UnqualifiedTableReference);
    }

    [Fact]
    public void QualifiedTableReference_NeverFiresUnqualified()
    {
        var findings = Scan("SELECT Id FROM dbo.Big WHERE Id = 1;");

        Assert.DoesNotContain(findings, f => f.Kind == QueryAntiPatternFindingKind.UnqualifiedTableReference);
    }

    [Fact]
    public void UnqualifiedCteReference_NeverFiresUnqualified()
    {
        var findings = Scan(
            "WITH Big AS (SELECT Id FROM dbo.A) SELECT Id FROM Big;");

        Assert.DoesNotContain(findings, f => f.Kind == QueryAntiPatternFindingKind.UnqualifiedTableReference);
    }

    [Fact]
    public void UnqualifiedTempTableReference_NeverFires()
    {
        var findings = Scan("CREATE TABLE #t (Id INT); SELECT Id FROM #t;");

        Assert.DoesNotContain(findings, f => f.Kind == QueryAntiPatternFindingKind.UnqualifiedTableReference);
    }

    [Fact]
    public void UnqualifiedReferenceToNonexistentTable_NeverFires()
    {
        var findings = Scan("SELECT Id FROM NoSuchTable WHERE Id = 1;");

        Assert.DoesNotContain(findings, f => f.Kind == QueryAntiPatternFindingKind.UnqualifiedTableReference);
    }

    [Fact]
    public void MergeTargetWithNoHoldlockHint_Fires()
    {
        var findings = Scan(
            "MERGE dbo.H AS t USING dbo.B AS s ON t.Id = s.AId "
            + "WHEN MATCHED THEN UPDATE SET t.V = 1 "
            + "WHEN NOT MATCHED THEN INSERT (Id) VALUES (s.AId);");

        var finding = Assert.Single(findings, f => f.Kind == QueryAntiPatternFindingKind.MergeMissingHoldlock);
        Assert.Equal(FindingConfidence.Medium, finding.Confidence);
    }

    [Theory]
    [InlineData("TABLOCK", false)]
    [InlineData("TABLOCKX", false)]
    [InlineData("HOLDLOCK", false)]
    [InlineData("UPDLOCK", true)]
    public void MergeTargetWithAWholeTableLockHint_HasNoRaceBetweenTheProbeAndTheInsert(string hint, bool fires)
    {
        var findings = Scan(
            $"MERGE dbo.H WITH ({hint}) AS t USING dbo.B AS s ON t.Id = s.AId "
            + "WHEN MATCHED THEN UPDATE SET t.V = 1 "
            + "WHEN NOT MATCHED THEN INSERT (Id) VALUES (s.AId);");

        Assert.Equal(fires, findings.Any(f => f.Kind == QueryAntiPatternFindingKind.MergeMissingHoldlock));
    }

    [Fact]
    public void MergeUnderSerializableIsolation_NeverFiresMissingHoldlock()
    {
        var findings = Scan(
            "SET TRANSACTION ISOLATION LEVEL SERIALIZABLE; "
            + "MERGE dbo.H AS t USING dbo.B AS s ON t.Id = s.AId "
            + "WHEN MATCHED THEN UPDATE SET t.V = 1 "
            + "WHEN NOT MATCHED THEN INSERT (Id) VALUES (s.AId);");

        Assert.DoesNotContain(findings, f => f.Kind == QueryAntiPatternFindingKind.MergeMissingHoldlock);
    }

    [Fact]
    public void MergeAfterIsolationIsLoweredBackToReadCommitted_StillFiresMissingHoldlock()
    {
        var findings = Scan(
            "SET TRANSACTION ISOLATION LEVEL SERIALIZABLE; SET TRANSACTION ISOLATION LEVEL READ COMMITTED; "
            + "MERGE dbo.H AS t USING dbo.B AS s ON t.Id = s.AId "
            + "WHEN MATCHED THEN UPDATE SET t.V = 1 "
            + "WHEN NOT MATCHED THEN INSERT (Id) VALUES (s.AId);");

        Assert.Single(findings, f => f.Kind == QueryAntiPatternFindingKind.MergeMissingHoldlock);
    }

    [Fact]
    public void MergeMatchingOnTheFullPrimaryKey_NeverFiresMissingHoldlock()
    {
        var findings = Scan(
            "MERGE dbo.A AS t USING dbo.B AS s ON t.Id = s.AId "
            + "WHEN NOT MATCHED THEN INSERT (Id) VALUES (s.AId);");

        Assert.DoesNotContain(findings, f => f.Kind == QueryAntiPatternFindingKind.MergeMissingHoldlock);
    }

    [Fact]
    public void MergeMatchingOnAColumnThatIsNotAUniqueKey_FiresMissingHoldlock()
    {
        var findings = Scan(
            "MERGE dbo.H AS t USING dbo.B AS s ON t.V = s.AId "
            + "WHEN NOT MATCHED THEN INSERT (Id, V) VALUES (s.AId, s.AId);");

        Assert.Contains(findings, f => f.Kind == QueryAntiPatternFindingKind.MergeMissingHoldlock);
    }

    [Theory]
    [InlineData("1 = 0")]
    [InlineData("0 = 1")]
    [InlineData("(1 = 0)")]
    public void MergeWithAConstantFalseMatchCondition_NeverFiresMissingHoldlock(string matchCondition)
    {
        var findings = Scan(
            $"MERGE dbo.H AS t USING dbo.B AS s ON {matchCondition} "
            + "WHEN NOT MATCHED THEN INSERT (Id, V) VALUES (s.AId, s.AId);");

        Assert.DoesNotContain(findings, f => f.Kind == QueryAntiPatternFindingKind.MergeMissingHoldlock);
    }

    [Fact]
    public void MergeWithAnUnqualifiedMatchColumn_NeverFiresMissingHoldlock()
    {
        var findings = Scan(
            "MERGE dbo.H AS t USING dbo.B AS s ON Id = s.AId "
            + "WHEN NOT MATCHED THEN INSERT (Id) VALUES (s.AId);");

        Assert.DoesNotContain(findings, f => f.Kind == QueryAntiPatternFindingKind.MergeMissingHoldlock);
    }

    [Fact]
    public void MergeTargetWithHoldlockHint_NeverFires()
    {
        var findings = Scan(
            "MERGE dbo.H WITH (HOLDLOCK) AS t USING dbo.B AS s ON t.Id = s.AId "
            + "WHEN MATCHED THEN UPDATE SET t.Id = t.Id "
            + "WHEN NOT MATCHED THEN INSERT (Id) VALUES (s.AId);");

        Assert.DoesNotContain(findings, f => f.Kind == QueryAntiPatternFindingKind.MergeMissingHoldlock);
    }

    [Fact]
    public void MergeWithoutAnInsertBranch_NeverFiresMissingHoldlock()
    {
        var findings = Scan(
            "MERGE dbo.H AS t USING dbo.B AS s ON t.Id = s.AId "
            + "WHEN MATCHED THEN UPDATE SET t.V = 1;");

        Assert.DoesNotContain(findings, f => f.Kind == QueryAntiPatternFindingKind.MergeMissingHoldlock);
    }

    [Fact]
    public void MergeTargetIsTemporaryTable_NeverFiresMissingHoldlock()
    {
        var findings = Scan(
            "CREATE TABLE #t (Id INT NOT NULL, AId INT NOT NULL); "
            + "MERGE #t AS t USING dbo.B AS s ON t.Id = s.AId "
            + "WHEN NOT MATCHED THEN INSERT (Id, AId) VALUES (s.AId, s.AId);");

        Assert.DoesNotContain(findings, f => f.Kind == QueryAntiPatternFindingKind.MergeMissingHoldlock);
    }

    [Fact]
    public void MergeTargetIsGlobalTemporaryTable_StillFiresMissingHoldlock()
    {
        var findings = Scan(
            "CREATE TABLE ##t (Id INT NOT NULL, AId INT NOT NULL); "
            + "MERGE ##t AS t USING dbo.B AS s ON t.Id = s.AId "
            + "WHEN NOT MATCHED THEN INSERT (Id, AId) VALUES (s.AId, s.AId);");

        Assert.Contains(findings, f => f.Kind == QueryAntiPatternFindingKind.MergeMissingHoldlock);
    }

    private static DatabaseCatalog CatalogWithCouponTable(bool ignoreDupKey, bool disabled = false)
    {
        var ddl = "CREATE TABLE dbo.Coupon (Code VARCHAR(20) NOT NULL, Pct INT NOT NULL);";
        var result = SqlScriptParser.ParseText("test.sql", ddl);
        Assert.False(result.HasErrors, string.Join("; ", result.Errors.Select(e => e.Message)));
        var catalog = CatalogBuilder.Build([result]);

        var existing = catalog.Find("dbo.Coupon")!;
        var index = new CatalogIndex(
            "UX_Coupon_Code", CatalogIndexKind.UniqueConstraint, IsUnique: true, KeyColumns: ["Code"],
            IncludedColumns: [], IgnoreDupKey: ignoreDupKey, IsDisabled: disabled);
        catalog.AddOrReplace(existing with { Indexes = [index] });
        return catalog;
    }

    private static IReadOnlyList<QueryAntiPatternFinding> ScanCoupon(string sql, bool ignoreDupKey, bool disabled = false)
    {
        var result = SqlScriptParser.ParseText("test.sql", sql);
        Assert.False(result.HasErrors, string.Join("; ", result.Errors.Select(e => e.Message)));
        return QueryAntiPatternScanner.Scan(result, CatalogWithCouponTable(ignoreDupKey, disabled));
    }

    [Fact]
    public void MultiRowInsert_IntoDisabledIgnoreDupKeyIndex_NeverFires()
    {
        var findings = ScanCoupon(
            "INSERT INTO dbo.Coupon (Code, Pct) VALUES ('SAVE10', 10), ('SAVE20', 20), ('SAVE10', 15);",
            ignoreDupKey: true,
            disabled: true);

        Assert.DoesNotContain(findings, f => f.Kind == QueryAntiPatternFindingKind.MultiRowInsertIgnoreDupKeyDrop);
    }

    [Fact]
    public void MultiRowInsert_IntoIgnoreDupKeyUniqueIndex_Fires()
    {
        var findings = ScanCoupon(
            "INSERT INTO dbo.Coupon (Code, Pct) VALUES ('SAVE10', 10), ('SAVE20', 20), ('SAVE10', 15);",
            ignoreDupKey: true);

        var finding = Assert.Single(findings, f => f.Kind == QueryAntiPatternFindingKind.MultiRowInsertIgnoreDupKeyDrop);
        Assert.Equal(FindingConfidence.High, finding.Confidence);
        Assert.Contains("UX_Coupon_Code", finding.DetailText);
    }

    [Fact]
    public void SingleRowInsert_IntoIgnoreDupKeyUniqueIndex_NeverFires()
    {

        var findings = ScanCoupon(
            "INSERT INTO dbo.Coupon (Code, Pct) VALUES ('SAVE10', 10);",
            ignoreDupKey: true);

        Assert.DoesNotContain(findings, f => f.Kind == QueryAntiPatternFindingKind.MultiRowInsertIgnoreDupKeyDrop);
    }

    [Fact]
    public void MultiRowInsert_IntoOrdinaryUniqueIndex_NeverFires()
    {

        var findings = ScanCoupon(
            "INSERT INTO dbo.Coupon (Code, Pct) VALUES ('SAVE10', 10), ('SAVE20', 20), ('SAVE10', 15);",
            ignoreDupKey: false);

        Assert.DoesNotContain(findings, f => f.Kind == QueryAntiPatternFindingKind.MultiRowInsertIgnoreDupKeyDrop);
    }

    [Fact]
    public void InsertSelect_IntoIgnoreDupKeyUniqueIndex_Fires()
    {
        var findings = ScanCoupon(
            "CREATE TABLE dbo.CouponSource (Code VARCHAR(20) NOT NULL, Pct INT NOT NULL); "
            + "INSERT INTO dbo.Coupon (Code, Pct) SELECT Code, Pct FROM dbo.CouponSource;",
            ignoreDupKey: true);

        Assert.Contains(findings, f => f.Kind == QueryAntiPatternFindingKind.MultiRowInsertIgnoreDupKeyDrop);
    }

    [Fact]
    public void MultiRowInsert_IntoIgnoreDupKeyUniqueIndex_FollowedByRowCountGuard_NeverFires()
    {
        var findings = ScanCoupon(
            """
            INSERT INTO dbo.Coupon (Code, Pct) VALUES ('SAVE10', 10), ('SAVE20', 20), ('SAVE10', 15);
            IF @@ROWCOUNT <> 3
            BEGIN
                THROW 51000, 'One or more coupon codes were duplicates and were not inserted.', 1;
            END
            """,
            ignoreDupKey: true);

        Assert.DoesNotContain(findings, f => f.Kind == QueryAntiPatternFindingKind.MultiRowInsertIgnoreDupKeyDrop);
    }

    private static IReadOnlyList<QueryAntiPatternFinding> ScanSwitch(string ddl, string switchSql)
    {
        var result = SqlScriptParser.ParseText("test.sql", $"{ddl}\nGO\n{switchSql}");
        Assert.False(result.HasErrors, string.Join("; ", result.Errors.Select(e => e.Message)));
        var catalog = CatalogBuilder.Build([result]);
        return QueryAntiPatternScanner.Scan(result, catalog);
    }

    private static DatabaseCatalog CatalogWithSwitchTables(
        IReadOnlyList<CatalogIndex> sourceIndexes, IReadOnlyList<CatalogIndex> targetIndexes)
    {
        var ddl = "CREATE TABLE dbo.SwSrc (Id INT NOT NULL, Code VARCHAR(20) NOT NULL, Pct INT NOT NULL); "
            + "CREATE TABLE dbo.SwTgt (Id INT NOT NULL, Code VARCHAR(20) NOT NULL, Pct INT NOT NULL);";
        var result = SqlScriptParser.ParseText("test.sql", ddl);
        Assert.False(result.HasErrors, string.Join("; ", result.Errors.Select(e => e.Message)));
        var catalog = CatalogBuilder.Build([result]);

        catalog.AddOrReplace(catalog.Find("dbo.SwSrc")! with { Indexes = sourceIndexes });
        catalog.AddOrReplace(catalog.Find("dbo.SwTgt")! with { Indexes = targetIndexes });
        return catalog;
    }

    private static IReadOnlyList<QueryAntiPatternFinding> ScanSwitchIndexes(
        IReadOnlyList<CatalogIndex> sourceIndexes, IReadOnlyList<CatalogIndex> targetIndexes)
    {
        var result = SqlScriptParser.ParseText("test.sql", "ALTER TABLE dbo.SwSrc SWITCH TO dbo.SwTgt;");
        Assert.False(result.HasErrors, string.Join("; ", result.Errors.Select(e => e.Message)));
        return QueryAntiPatternScanner.Scan(result, CatalogWithSwitchTables(sourceIndexes, targetIndexes));
    }

    private static DatabaseCatalog CatalogWithSwitchConstraints(
        IReadOnlyList<CatalogCheckConstraint> checkConstraints, IReadOnlyList<ForeignKeyRelationship> foreignKeys)
    {
        var ddl = "CREATE TABLE dbo.SwRef (Id INT NOT NULL); "
            + "CREATE TABLE dbo.SwSrc (Id INT NOT NULL, RegionId INT NOT NULL); "
            + "CREATE TABLE dbo.SwTgt (Id INT NOT NULL, RegionId INT NOT NULL);";
        var result = SqlScriptParser.ParseText("test.sql", ddl);
        Assert.False(result.HasErrors, string.Join("; ", result.Errors.Select(e => e.Message)));
        var catalog = CatalogBuilder.Build([result]);

        foreach (var check in checkConstraints)
        {
            catalog.AddCheckConstraint(check);
        }

        foreach (var fk in foreignKeys)
        {
            catalog.AddForeignKey(fk);
        }

        return catalog;
    }

    private static IReadOnlyList<QueryAntiPatternFinding> ScanSwitchConstraints(
        IReadOnlyList<CatalogCheckConstraint> checkConstraints, IReadOnlyList<ForeignKeyRelationship> foreignKeys)
    {
        var result = SqlScriptParser.ParseText("test.sql", "ALTER TABLE dbo.SwSrc SWITCH TO dbo.SwTgt;");
        Assert.False(result.HasErrors, string.Join("; ", result.Errors.Select(e => e.Message)));
        return QueryAntiPatternScanner.Scan(result, CatalogWithSwitchConstraints(checkConstraints, foreignKeys));
    }

    private static IReadOnlyList<QueryAntiPatternFinding> ScanSwitchTargetOnlyIndexes(
        IReadOnlyList<CatalogIndex> sourceIndexes, IReadOnlyList<CatalogIndex> targetIndexes)
    {
        var result = SqlScriptParser.ParseText("test.sql", "ALTER TABLE dbo.SwSrc SWITCH TO dbo.SwTgt;");
        Assert.False(result.HasErrors, string.Join("; ", result.Errors.Select(e => e.Message)));
        return QueryAntiPatternScanner.Scan(result, CatalogWithSwitchTables(sourceIndexes, targetIndexes));
    }

    private static DatabaseCatalog CatalogWithSwitchFullTextIndexes(bool sourceHasFullTextIndex, bool targetHasFullTextIndex)
    {
        var ddl = "CREATE TABLE dbo.SwSrc (Id INT NOT NULL); CREATE TABLE dbo.SwTgt (Id INT NOT NULL);";
        var result = SqlScriptParser.ParseText("test.sql", ddl);
        Assert.False(result.HasErrors, string.Join("; ", result.Errors.Select(e => e.Message)));
        var catalog = CatalogBuilder.Build([result]);

        catalog.AddOrReplace(catalog.Find("dbo.SwSrc")! with { HasFullTextIndex = sourceHasFullTextIndex });
        catalog.AddOrReplace(catalog.Find("dbo.SwTgt")! with { HasFullTextIndex = targetHasFullTextIndex });
        return catalog;
    }

    private static IReadOnlyList<QueryAntiPatternFinding> ScanSwitchFullTextIndexes(bool sourceHasFullTextIndex, bool targetHasFullTextIndex)
    {
        var result = SqlScriptParser.ParseText("test.sql", "ALTER TABLE dbo.SwSrc SWITCH TO dbo.SwTgt;");
        Assert.False(result.HasErrors, string.Join("; ", result.Errors.Select(e => e.Message)));
        return QueryAntiPatternScanner.Scan(result, CatalogWithSwitchFullTextIndexes(sourceHasFullTextIndex, targetHasFullTextIndex));
    }

    private static DatabaseCatalog CatalogWithSwitchFilegroups(
        string? sourceFilegroup, bool sourceReadOnly, string? targetFilegroup, bool targetReadOnly)
    {
        var ddl = "CREATE TABLE dbo.SwSrc (Id INT NOT NULL); CREATE TABLE dbo.SwTgt (Id INT NOT NULL);";
        var result = SqlScriptParser.ParseText("test.sql", ddl);
        Assert.False(result.HasErrors, string.Join("; ", result.Errors.Select(e => e.Message)));
        var catalog = CatalogBuilder.Build([result]);

        catalog.AddOrReplace(catalog.Find("dbo.SwSrc")! with { FilegroupName = sourceFilegroup, FilegroupIsReadOnly = sourceReadOnly });
        catalog.AddOrReplace(catalog.Find("dbo.SwTgt")! with { FilegroupName = targetFilegroup, FilegroupIsReadOnly = targetReadOnly });
        return catalog;
    }

    private static IReadOnlyList<QueryAntiPatternFinding> ScanSwitchFilegroups(
        string? sourceFilegroup, bool sourceReadOnly, string? targetFilegroup, bool targetReadOnly)
    {
        var result = SqlScriptParser.ParseText("test.sql", "ALTER TABLE dbo.SwSrc SWITCH TO dbo.SwTgt;");
        Assert.False(result.HasErrors, string.Join("; ", result.Errors.Select(e => e.Message)));
        return QueryAntiPatternScanner.Scan(result, CatalogWithSwitchFilegroups(sourceFilegroup, sourceReadOnly, targetFilegroup, targetReadOnly));
    }

    private static DatabaseCatalog CatalogWithSwitchTemporal(bool sourceIsTemporal, bool targetIsTemporal)
    {
        var ddl = "CREATE TABLE dbo.SwSrc (Id INT NOT NULL); CREATE TABLE dbo.SwTgt (Id INT NOT NULL);";
        var result = SqlScriptParser.ParseText("test.sql", ddl);
        Assert.False(result.HasErrors, string.Join("; ", result.Errors.Select(e => e.Message)));
        var catalog = CatalogBuilder.Build([result]);

        if (sourceIsTemporal)
        {
            catalog.AddTemporalTablePair(new TemporalTablePair("dbo.SwSrc", "dbo.SwSrcHistory"));
        }

        if (targetIsTemporal)
        {
            catalog.AddTemporalTablePair(new TemporalTablePair("dbo.SwTgt", "dbo.SwTgtHistory"));
        }

        return catalog;
    }

    private static IReadOnlyList<QueryAntiPatternFinding> ScanSwitchTemporal(bool sourceIsTemporal, bool targetIsTemporal)
    {
        var result = SqlScriptParser.ParseText("test.sql", "ALTER TABLE dbo.SwSrc SWITCH TO dbo.SwTgt;");
        Assert.False(result.HasErrors, string.Join("; ", result.Errors.Select(e => e.Message)));
        return QueryAntiPatternScanner.Scan(result, CatalogWithSwitchTemporal(sourceIsTemporal, targetIsTemporal));
    }

    private static DatabaseCatalog CatalogWithSwitchRuleConstraint(bool sourceHasRule, bool targetHasRule)
    {
        var ddl = "CREATE TABLE dbo.SwSrc (Id INT NOT NULL); CREATE TABLE dbo.SwTgt (Id INT NOT NULL);";
        var result = SqlScriptParser.ParseText("test.sql", ddl);
        Assert.False(result.HasErrors, string.Join("; ", result.Errors.Select(e => e.Message)));
        var catalog = CatalogBuilder.Build([result]);

        catalog.AddOrReplace(catalog.Find("dbo.SwSrc")! with { HasRuleConstraint = sourceHasRule });
        catalog.AddOrReplace(catalog.Find("dbo.SwTgt")! with { HasRuleConstraint = targetHasRule });
        return catalog;
    }

    private static IReadOnlyList<QueryAntiPatternFinding> ScanSwitchRuleConstraint(bool sourceHasRule, bool targetHasRule)
    {
        var result = SqlScriptParser.ParseText("test.sql", "ALTER TABLE dbo.SwSrc SWITCH TO dbo.SwTgt;");
        Assert.False(result.HasErrors, string.Join("; ", result.Errors.Select(e => e.Message)));
        return QueryAntiPatternScanner.Scan(result, CatalogWithSwitchRuleConstraint(sourceHasRule, targetHasRule));
    }

    private static DatabaseCatalog CatalogWithSwitchCdc(bool sourceDisallowed, bool targetDisallowed)
    {
        var ddl = "CREATE TABLE dbo.SwSrc (Id INT NOT NULL); CREATE TABLE dbo.SwTgt (Id INT NOT NULL);";
        var result = SqlScriptParser.ParseText("test.sql", ddl);
        Assert.False(result.HasErrors, string.Join("; ", result.Errors.Select(e => e.Message)));
        var catalog = CatalogBuilder.Build([result]);

        catalog.AddOrReplace(catalog.Find("dbo.SwSrc")! with { CdcPartitionSwitchDisallowed = sourceDisallowed });
        catalog.AddOrReplace(catalog.Find("dbo.SwTgt")! with { CdcPartitionSwitchDisallowed = targetDisallowed });
        return catalog;
    }

    private static IReadOnlyList<QueryAntiPatternFinding> ScanSwitchCdc(string switchSql, bool sourceDisallowed, bool targetDisallowed)
    {
        var result = SqlScriptParser.ParseText("test.sql", switchSql);
        Assert.False(result.HasErrors, string.Join("; ", result.Errors.Select(e => e.Message)));
        return QueryAntiPatternScanner.Scan(result, CatalogWithSwitchCdc(sourceDisallowed, targetDisallowed));
    }

    private static DatabaseCatalog CatalogWithSwitchPartitionFilegroups(
        string? sourceScheme, string? targetScheme, IEnumerable<(string Scheme, int PartitionNumber, string Filegroup)> mappings)
    {
        var ddl = "CREATE TABLE dbo.SwSrc (Id INT NOT NULL); CREATE TABLE dbo.SwTgt (Id INT NOT NULL);";
        var result = SqlScriptParser.ParseText("test.sql", ddl);
        Assert.False(result.HasErrors, string.Join("; ", result.Errors.Select(e => e.Message)));
        var catalog = CatalogBuilder.Build([result]);

        catalog.AddOrReplace(catalog.Find("dbo.SwSrc")! with { PartitionSchemeName = sourceScheme });
        catalog.AddOrReplace(catalog.Find("dbo.SwTgt")! with { PartitionSchemeName = targetScheme });

        foreach (var (scheme, partitionNumber, filegroup) in mappings)
        {
            catalog.AddPartitionFilegroup(scheme, partitionNumber, filegroup);
        }

        return catalog;
    }

    private static IReadOnlyList<QueryAntiPatternFinding> ScanSwitchPartitionFilegroups(
        string switchSql, string? sourceScheme, string? targetScheme, IEnumerable<(string Scheme, int PartitionNumber, string Filegroup)> mappings)
    {
        var result = SqlScriptParser.ParseText("test.sql", switchSql);
        Assert.False(result.HasErrors, string.Join("; ", result.Errors.Select(e => e.Message)));
        return QueryAntiPatternScanner.Scan(result, CatalogWithSwitchPartitionFilegroups(sourceScheme, targetScheme, mappings));
    }

    [Fact]
    public void AlterTableSwitch_NeitherTableResolves_NoFindingsAndDoesNotThrow()
    {
        var findings = ScanSwitch(
            "CREATE TABLE dbo.SwOther (Id INT NOT NULL);",
            "ALTER TABLE dbo.NoSuchSrc SWITCH PARTITION 1 TO dbo.NoSuchTgt PARTITION 1;");

        Assert.Empty(findings);
    }

    [Fact]
    public void AlterProcedure_TableValuedParameterReadAsTableSource_AtCompat170_FiresTableVariablePspSkip()
    {
        var findings = Scan(
            "CREATE TYPE dbo.IdList AS TABLE (Id INT NOT NULL PRIMARY KEY);\nGO\n"
            + "ALTER PROCEDURE dbo.P @id INT, @ids dbo.IdList READONLY AS SELECT i.Id FROM @ids i JOIN dbo.Big b ON b.Id = i.Id WHERE b.Id = @id;",
            compatibilityLevel: 170);

        Assert.Single(findings, f => f.Kind == QueryAntiPatternFindingKind.TableVariablePspSkip);
    }

    [Fact]
    public void CreateOrAlterProcedure_TableValuedParameterReadAsTableSource_AtCompat170_FiresTableVariablePspSkip()
    {
        var findings = Scan(
            "CREATE TYPE dbo.IdList AS TABLE (Id INT NOT NULL PRIMARY KEY);\nGO\n"
            + "CREATE OR ALTER PROCEDURE dbo.P @id INT, @ids dbo.IdList READONLY AS SELECT i.Id FROM @ids i JOIN dbo.Big b ON b.Id = i.Id WHERE b.Id = @id;",
            compatibilityLevel: 170);

        Assert.Single(findings, f => f.Kind == QueryAntiPatternFindingKind.TableVariablePspSkip);
    }

    [Fact]
    public void AlterFunction_TableValuedParameterReadAsTableSource_AtCompat170_NeverFiresTableVariablePspSkip()
    {
        var findings = Scan(
            "CREATE TYPE dbo.IdList AS TABLE (Id INT NOT NULL PRIMARY KEY);\nGO\n"
            + "ALTER FUNCTION dbo.F (@id INT, @ids dbo.IdList READONLY) RETURNS TABLE AS RETURN SELECT Id FROM @ids WHERE Id = @id;",
            compatibilityLevel: 170);

        Assert.DoesNotContain(findings, f => f.Kind == QueryAntiPatternFindingKind.TableVariablePspSkip);
    }

    [Fact]
    public void CreateOrAlterFunction_TableValuedParameterReadAsTableSource_AtCompat170_NeverFiresTableVariablePspSkip()
    {
        var findings = Scan(
            "CREATE TYPE dbo.IdList AS TABLE (Id INT NOT NULL PRIMARY KEY);\nGO\n"
            + "CREATE OR ALTER FUNCTION dbo.F (@id INT, @ids dbo.IdList READONLY) RETURNS TABLE AS RETURN SELECT Id FROM @ids WHERE Id = @id;",
            compatibilityLevel: 170);

        Assert.DoesNotContain(findings, f => f.Kind == QueryAntiPatternFindingKind.TableVariablePspSkip);
    }

    [Fact]
    public void ScalarParameter_AtCompat170_NeverFiresTableVariablePspSkip()
    {
        var findings = Scan(
            "CREATE PROCEDURE dbo.P @id INT AS SELECT @id;",
            compatibilityLevel: 170);

        Assert.DoesNotContain(findings, f => f.Kind == QueryAntiPatternFindingKind.TableVariablePspSkip);
    }

    [Fact]
    public void TableValuedParameterUsedInFromClause_BelowCompat150_NeverFiresLowCompatKind()
    {
        var findings = Scan(
            "CREATE TYPE dbo.IdList AS TABLE (Id INT NOT NULL PRIMARY KEY);\nGO\n"
            + "CREATE PROCEDURE dbo.P @id INT, @ids dbo.IdList READONLY AS SELECT Id FROM @ids WHERE Id = @id;",
            compatibilityLevel: 130);

        Assert.DoesNotContain(findings, f => f.Kind == QueryAntiPatternFindingKind.TableVariableLowCompatEstimate);
    }

    [Fact]
    public void MultiRowInsert_IntoUnresolvableTable_NeverFires()
    {
        var findings = Scan("INSERT INTO dbo.NoSuchTable (Id) VALUES (1), (2);");

        Assert.DoesNotContain(findings, f => f.Kind == QueryAntiPatternFindingKind.MultiRowInsertIgnoreDupKeyDrop);
    }

    [Fact]
    public void ParenthesizedJoin_UnqualifiedTableReferenceInsideParentheses_Fires()
    {
        var findings = Scan("SELECT a.Id FROM (Big a JOIN dbo.A b ON a.Id = b.Id);");

        Assert.Contains(findings, f => f.Kind == QueryAntiPatternFindingKind.UnqualifiedTableReference);
    }

    [Fact]
    public void MergeTargetIsTableVariable_NeverFiresMissingHoldlock()
    {
        var findings = Scan(
            "DECLARE @t TABLE (Id INT NOT NULL, AId INT NOT NULL); "
            + "MERGE @t AS t USING dbo.B AS s ON t.Id = s.AId "
            + "WHEN MATCHED THEN UPDATE SET t.Id = t.Id "
            + "WHEN NOT MATCHED THEN INSERT (Id, AId) VALUES (s.AId, s.AId);");

        Assert.DoesNotContain(findings, f => f.Kind == QueryAntiPatternFindingKind.MergeMissingHoldlock);
    }

    [Fact]
    public void CreateFunction_TableValuedParameterReadAsTableSource_AtCompat170_NeverFiresTableVariablePspSkip()
    {
        var findings = Scan(
            "CREATE TYPE dbo.IdList AS TABLE (Id INT NOT NULL PRIMARY KEY);\nGO\n"
            + "CREATE FUNCTION dbo.F (@id INT, @ids dbo.IdList READONLY) RETURNS TABLE AS RETURN SELECT Id FROM @ids WHERE Id = @id;",
            compatibilityLevel: 170);

        Assert.DoesNotContain(findings, f => f.Kind == QueryAntiPatternFindingKind.TableVariablePspSkip);
    }

    [Fact]
    public void TableVariableReadThroughParenthesizedJoinInLoop_Fires()
    {
        var findings = Scan(
            "DECLARE @t TABLE (Id INT); DECLARE @i INT = 0; DECLARE @c INT; "
            + "WHILE @i < 5 BEGIN "
            + "INSERT INTO @t SELECT Id FROM dbo.Big WHERE Id = @i; "
            + "SELECT @c = COUNT(*) FROM (@t t JOIN dbo.A a ON t.Id = a.Id); "
            + "SET @i = @i + 1; END;");

        Assert.Single(findings, f => f.Kind == QueryAntiPatternFindingKind.TableVariableStaleEstimateInLoop);
    }

    [Fact]
    public void NestedWhileLoop_InnerLoopReadNotTraversedForOuterLoopAnalysis()
    {
        var findings = Scan(
            "DECLARE @t TABLE (Id INT); DECLARE @i INT = 0; DECLARE @c INT; "
            + "WHILE @i < 5 BEGIN "
            + "INSERT INTO @t SELECT Id FROM dbo.Big WHERE Id = @i; "
            + "WHILE 1 = 0 BEGIN SELECT @c = COUNT(*) FROM @t; BREAK; END; "
            + "SET @i = @i + 1; END;");

        Assert.DoesNotContain(findings, f => f.Kind == QueryAntiPatternFindingKind.TableVariableStaleEstimateInLoop);
    }

    [Fact]
    public void WhileLoopMergeIntoTableVariable_ReadOfSameVariable_Fires()
    {
        var findings = Scan(
            "DECLARE @t TABLE (Id INT NOT NULL, AId INT NOT NULL); DECLARE @i INT = 0; DECLARE @c INT; "
            + "WHILE @i < 5 BEGIN "
            + "MERGE @t AS tgt USING dbo.B AS s ON tgt.Id = s.AId "
            + "WHEN MATCHED THEN UPDATE SET tgt.Id = tgt.Id "
            + "WHEN NOT MATCHED THEN INSERT (Id, AId) VALUES (s.AId, s.AId); "
            + "SELECT @c = COUNT(*) FROM @t; "
            + "SET @i = @i + 1; END;");

        Assert.Single(findings, f => f.Kind == QueryAntiPatternFindingKind.TableVariableStaleEstimateInLoop);
    }

    [Fact]
    public void WhileLoopUpdateOutputIntoTableVariable_ReadOfSameVariable_Fires()
    {
        var findings = Scan(
            "DECLARE @t TABLE (Id INT); DECLARE @i INT = 0; DECLARE @c INT; "
            + "WHILE @i < 5 BEGIN "
            + "UPDATE dbo.Big SET Col = 'x' OUTPUT inserted.Id INTO @t WHERE Id = @i; "
            + "SELECT @c = COUNT(*) FROM @t; "
            + "SET @i = @i + 1; END;");

        Assert.Single(findings, f => f.Kind == QueryAntiPatternFindingKind.TableVariableStaleEstimateInLoop);
    }

    [Fact]
    public void WhileLoopUpdateWithVariableOnLeftOfComparison_Fires()
    {
        var findings = Scan(
            "DECLARE @i INT = 0; "
            + "WHILE @i < 100 BEGIN "
            + "UPDATE dbo.Big SET Col = 'x' WHERE @i = Id; "
            + "SET @i = @i + 1; END;");

        Assert.Single(findings, f => f.Kind == QueryAntiPatternFindingKind.RbarSingleRowLoopDml);
    }

    [Fact]
    public void NestedWhileLoop_InnerLoopDmlNotTraversedForOuterLoopAnalysis()
    {
        var findings = Scan(
            "DECLARE @i INT = 0; "
            + "WHILE @i < 100 BEGIN "
            + "WHILE 1 = 0 BEGIN UPDATE dbo.Big SET Col = 'x' WHERE Id = @i; BREAK; END; "
            + "SET @i = @i + 1; END;");

        Assert.DoesNotContain(findings, f => f.Kind == QueryAntiPatternFindingKind.RbarSingleRowLoopDml);
    }

    [Fact]
    public void WhileLoopUpdateComparingTwoColumns_NeverFires()
    {
        var findings = Scan(
            "DECLARE @i INT = 0; "
            + "WHILE @i < 100 BEGIN "
            + "UPDATE dbo.C SET AId = 1 WHERE Id = AId; "
            + "SET @i = @i + 1; END;");

        Assert.DoesNotContain(findings, f => f.Kind == QueryAntiPatternFindingKind.RbarSingleRowLoopDml);
    }

    [Fact]
    public void CountStarAssignedThenComparedInFollowingWhileLoop_Fires()
    {
        var findings = Scan(
            "DECLARE @cnt INT; SELECT @cnt = COUNT(*) FROM dbo.Big; WHILE @cnt > 0 BEGIN BREAK; END;");

        Assert.Single(findings, f => f.Kind == QueryAntiPatternFindingKind.CountStarVariableExistenceCheck);
    }

    [Fact]
    public void CountStarAssignedThenComparedLessThanZero_NeverFires()
    {
        var findings = Scan(
            "DECLARE @cnt INT; SELECT @cnt = COUNT(*) FROM dbo.Big; IF @cnt < 0 SELECT 1;");

        Assert.DoesNotContain(findings, f => f.Kind == QueryAntiPatternFindingKind.CountStarVariableExistenceCheck);
    }

    [Theory]
    [InlineData("IF 0 > @cnt SELECT 1;")]
    [InlineData("IF 5 <= @cnt SELECT 1;")]
    public void CountStarAssignedThenComparedLiteralFirst_VariousForms_NeverFire(string ifStatement)
    {
        var findings = Scan($"DECLARE @cnt INT; SELECT @cnt = COUNT(*) FROM dbo.Big; {ifStatement}");

        Assert.DoesNotContain(findings, f => f.Kind == QueryAntiPatternFindingKind.CountStarVariableExistenceCheck);
    }

    [Fact]
    public void CountStarAssignedThenComparedLiteralFirstNotEqual_Fires()
    {
        var findings = Scan(
            "DECLARE @cnt INT; SELECT @cnt = COUNT(*) FROM dbo.Big; IF 0 <> @cnt SELECT 1;");

        Assert.Single(findings, f => f.Kind == QueryAntiPatternFindingKind.CountStarVariableExistenceCheck);
    }

    [Fact]
    public void CountStarAssignedThenComparedAgainstAnotherVariable_NeverFires()
    {
        var findings = Scan(
            "DECLARE @cnt INT; DECLARE @other INT = 0; SELECT @cnt = COUNT(*) FROM dbo.Big; IF @cnt > @other SELECT 1;");

        Assert.DoesNotContain(findings, f => f.Kind == QueryAntiPatternFindingKind.CountStarVariableExistenceCheck);
    }

    [Theory]
    [InlineData("IF @cnt > 0 SELECT 1; PRINT @cnt;")]
    [InlineData("IF @cnt > 0 SELECT @cnt;")]
    [InlineData("IF @cnt > 0 SELECT 1; SELECT @cnt AS N;")]
    [InlineData("IF @cnt > 0 SELECT 1; EXEC dbo.Reader @cnt;")]
    public void CountStarAssignedThenComparedToZeroButUsedAgain_NeverFires(string rest)
    {
        var findings = Scan(
            $"CREATE PROCEDURE dbo.Reader @n INT AS SELECT @n;{Environment.NewLine}GO{Environment.NewLine}DECLARE @cnt INT; SELECT @cnt = COUNT(*) FROM dbo.Big; {rest}");

        Assert.DoesNotContain(findings, f => f.Kind == QueryAntiPatternFindingKind.CountStarVariableExistenceCheck);
    }

    [Fact]
    public void CountStarIntoOutputParameterThenComparedToZero_NeverFires()
    {
        var findings = Scan(
            "CREATE PROCEDURE dbo.Counter @cnt INT OUTPUT AS BEGIN SELECT @cnt = COUNT(*) FROM dbo.Big; IF @cnt > 0 SELECT 1; END;");

        Assert.DoesNotContain(findings, f => f.Kind == QueryAntiPatternFindingKind.CountStarVariableExistenceCheck);
    }

    [Fact]
    public void CountStarVariableReassignedAndComparedAgain_FiresForEachCountAssignment()
    {
        var findings = Scan(
            "DECLARE @cnt INT; SELECT @cnt = COUNT(*) FROM dbo.Big; IF @cnt > 0 SELECT 1; SELECT @cnt = COUNT(*) FROM dbo.Big WHERE Col = 'x'; IF @cnt = 0 SELECT 2;");

        Assert.Equal(2, findings.Count(f => f.Kind == QueryAntiPatternFindingKind.CountStarVariableExistenceCheck));
    }

    [Fact]
    public void SelectDistinctJoinToDerivedTable_NeverFiresDistinctMaskingJoinFanout()
    {
        var findings = Scan(
            "SELECT DISTINCT a.Id FROM dbo.A a JOIN (SELECT AId FROM dbo.C) c ON a.Id = c.AId;");

        Assert.DoesNotContain(findings, f => f.Kind == QueryAntiPatternFindingKind.DistinctMaskingJoinFanout);
    }

    [Fact]
    public void SelectDistinctJoinOnUnresolvableTable_NeverFiresDistinctMaskingJoinFanout()
    {
        var findings = Scan(
            "SELECT DISTINCT a.Id FROM dbo.A a JOIN dbo.NoSuchTable n ON a.Id = n.AId;");

        Assert.DoesNotContain(findings, f => f.Kind == QueryAntiPatternFindingKind.DistinctMaskingJoinFanout);
    }

    [Fact]
    public void SelectDistinctJoinWithNoAliasQualifiedEqualityColumn_NeverFiresDistinctMaskingJoinFanout()
    {
        var findings = Scan(
            "SELECT DISTINCT a.Id FROM dbo.A a JOIN dbo.C c ON 1 = 1;");

        Assert.DoesNotContain(findings, f => f.Kind == QueryAntiPatternFindingKind.DistinctMaskingJoinFanout);
    }

    [Theory]
    [InlineData(160, 140, true)]
    [InlineData(140, 160, false)]
    public void TableVariableJoin_IsJudgedAtTheStatementsHintedCompatibilityLevel(int databaseLevel, int hintedLevel, bool fires)
    {
        var findings = Scan(
            "DECLARE @t TABLE (Id INT); INSERT INTO @t SELECT Id FROM dbo.Big; "
            + $"SELECT b.Id FROM dbo.Big b JOIN @t t ON b.Id = t.Id OPTION (USE HINT('QUERY_OPTIMIZER_COMPATIBILITY_LEVEL_{hintedLevel}'));",
            databaseLevel);

        Assert.Equal(fires, findings.Any(f => f.Kind == QueryAntiPatternFindingKind.TableVariableLowCompatEstimate));
    }

    [Theory]
    [InlineData(160, 140, false)]
    [InlineData(140, 160, true)]
    public void StaleLoopEstimate_IsJudgedAtTheReadingStatementsHintedCompatibilityLevel(int databaseLevel, int hintedLevel, bool fires)
    {
        var findings = Scan(
            "DECLARE @t TABLE (Id INT); DECLARE @i INT = 0; DECLARE @c INT; WHILE @i < 5 BEGIN "
            + "INSERT INTO @t SELECT Id FROM dbo.Big WHERE Id = @i; "
            + $"SELECT @c = COUNT(Id) FROM @t OPTION (USE HINT('QUERY_OPTIMIZER_COMPATIBILITY_LEVEL_{hintedLevel}')); SET @i = @i + 1; END;",
            databaseLevel);

        Assert.Equal(fires, findings.Any(f => f.Kind == QueryAntiPatternFindingKind.TableVariableStaleEstimateInLoop));
    }

    [Theory]
    [InlineData("SELECT Id FROM @ids;")]
    [InlineData("SELECT b.Id FROM dbo.Big b JOIN @ids i ON i.Id = b.Id;")]
    [InlineData("SELECT b.Id FROM dbo.Big b JOIN @ids i ON i.Id = b.Id WHERE b.Id > @CustomerId;")]
    public void TableValuedParameterInAStatementWithNoParameterEquality_NeverFiresTableVariablePspSkip(string statement)
    {
        var findings = Scan(
            "CREATE TYPE dbo.IdList AS TABLE (Id INT NOT NULL PRIMARY KEY);\nGO\n"
            + $"CREATE PROCEDURE dbo.P @CustomerId INT, @ids dbo.IdList READONLY AS {statement}",
            compatibilityLevel: 170);

        Assert.DoesNotContain(findings, f => f.Kind == QueryAntiPatternFindingKind.TableVariablePspSkip);
    }

    [Theory]
    [InlineData("WHERE A = @i AND B = @i", true)]
    [InlineData("WHERE (B = 1) AND (A = @i)", true)]
    [InlineData("WHERE A = @i", false)]
    [InlineData("WHERE A = @i AND V = @i", false)]
    [InlineData("WHERE A = @i AND B > @i", false)]
    [InlineData("WHERE A = 1 AND B = 2", false)]
    public void WhileLoopDmlOnACompositeKey_FiresOnlyWhenEveryKeyColumnIsEquated(string where, bool fires)
    {
        var findings = Scan(
            "CREATE TABLE dbo.K (A INT NOT NULL, B INT NOT NULL, V INT NOT NULL, PRIMARY KEY (A, B));\nGO\n"
            + $"DECLARE @i INT = 0; WHILE @i < 100 BEGIN UPDATE dbo.K SET V = 0 {where}; SET @i = @i + 1; END;");

        Assert.Equal(fires, findings.Any(f => f.Kind == QueryAntiPatternFindingKind.RbarSingleRowLoopDml));
    }

    [Theory]
    [InlineData(160, "SELECT i.Id FROM @ids i JOIN dbo.Big b ON b.Id = i.Id WHERE b.Id = @id;", true)]
    [InlineData(160, "DELETE FROM dbo.Big WHERE Id = @id AND Id IN (SELECT Id FROM @ids);", false)]
    [InlineData(160, "INSERT INTO dbo.Big (Id) SELECT Id FROM @ids WHERE Id = @id;", false)]
    [InlineData(170, "DELETE FROM dbo.Big WHERE Id = @id AND Id IN (SELECT Id FROM @ids);", true)]
    [InlineData(150, "SELECT Id FROM @ids WHERE Id = @id;", false)]
    public void TableValuedParameterPspSkip_StartsAtCompat160ForSelectAndAt170ForDml(int level, string statement, bool fires)
    {
        var findings = Scan(
            "CREATE TYPE dbo.IdList AS TABLE (Id INT NOT NULL PRIMARY KEY);\nGO\n"
            + $"CREATE PROCEDURE dbo.P @id INT, @ids dbo.IdList READONLY AS {statement}",
            compatibilityLevel: level);

        Assert.Equal(fires, findings.Any(f => f.Kind == QueryAntiPatternFindingKind.TableVariablePspSkip));
    }

    [Theory]
    [InlineData("SET @i = 1;", false)]
    [InlineData("SELECT @i = 1 + 2;", false)]
    [InlineData("SET @i += 1;", true)]
    [InlineData("SET @i = @i + 1;", true)]
    [InlineData("SELECT @i = Id FROM dbo.Big;", true)]
    [InlineData("SET @i = (SELECT MAX(Id) FROM dbo.Big);", true)]
    public void LoopDml_NeedsAKeyThatCanChangeBetweenIterations(string assignment, bool fires)
    {
        var findings = Scan(
            "DECLARE @i INT = 0, @n INT = 0; WHILE @n < 100 BEGIN "
            + $"UPDATE dbo.Big SET Col = 'x' WHERE Id = @i; {assignment} SET @n = @n + 1; END;");

        Assert.Equal(fires, findings.Any(f => f.Kind == QueryAntiPatternFindingKind.RbarSingleRowLoopDml));
    }

    [Theory]
    [InlineData("SELECT DISTINCT c.Id, p.Id FROM dbo.Cust AS c JOIN dbo.Phones AS p ON p.CustId = c.Id;", false)]
    [InlineData("SELECT DISTINCT c.Id, p.* FROM dbo.Cust AS c JOIN dbo.Phones AS p ON p.CustId = c.Id;", false)]
    [InlineData("SELECT DISTINCT c.Id, p.Phone FROM dbo.Cust AS c JOIN dbo.Phones AS p ON p.CustId = c.Id;", true)]
    [InlineData("SELECT DISTINCT c.Id, p.Id + 0 FROM dbo.Cust AS c JOIN dbo.Phones AS p ON p.CustId = c.Id;", true)]
    public void DistinctProjectingTheJoinedUniqueKey_HidesNoFanout(string sql, bool fires)
    {
        var findings = Scan(
            "CREATE TABLE dbo.Cust (Id INT NOT NULL PRIMARY KEY); "
            + "CREATE TABLE dbo.Phones (Id INT NOT NULL PRIMARY KEY, CustId INT NOT NULL, Phone INT NOT NULL);\nGO\n" + sql);

        Assert.Equal(fires, findings.Any(f => f.Kind == QueryAntiPatternFindingKind.DistinctMaskingJoinFanout));
    }

    [Theory]
    [InlineData("SELECT DISTINCT p.Id, p.Name FROM dbo.Child AS c JOIN dbo.Parent AS p ON p.Id = c.ParentId;", QueryAntiPatternFindingKind.DistinctMaskingJoinFanout, true)]
    [InlineData("SELECT DISTINCT c.Id, p.Name FROM dbo.Child AS c JOIN dbo.Parent AS p ON p.Id = c.ParentId;", QueryAntiPatternFindingKind.DistinctMaskingJoinFanout, false)]
    [InlineData("DECLARE @n INT; SET @n = (SELECT COUNT(*) FROM dbo.Child WHERE ParentId = 1); IF @n > 0 SELECT 1;", QueryAntiPatternFindingKind.CountStarVariableExistenceCheck, true)]
    [InlineData("DECLARE @n INT; SELECT @n = COUNT(*) FROM dbo.Child WHERE ParentId = 1; IF @n < 1 SELECT 1;", QueryAntiPatternFindingKind.CountStarVariableExistenceCheck, true)]
    [InlineData("DECLARE @n INT; SELECT @n = COUNT(*) FROM dbo.Child WHERE ParentId = 1; IF @n <= 0 SELECT 1;", QueryAntiPatternFindingKind.CountStarVariableExistenceCheck, true)]
    [InlineData("DECLARE @n INT; SET @n = (SELECT COUNT(*) FROM dbo.Child GROUP BY ParentId); IF @n > 0 SELECT 1;", QueryAntiPatternFindingKind.CountStarVariableExistenceCheck, false)]
    [InlineData("DECLARE @t TABLE (Id INT); SELECT Id FROM @t OPTION (USE HINT('DISABLE_DEFERRED_COMPILATION_TV'));", QueryAntiPatternFindingKind.TableVariableLowCompatEstimate, false)]
    public void DistinctCountAndHintShapes(string sql, QueryAntiPatternFindingKind kind, bool fires)
    {
        var result = SqlScriptParser.ParseText(
            "shapes.sql",
            "CREATE TABLE dbo.Parent (Id INT NOT NULL PRIMARY KEY, Name VARCHAR(10) NULL);\n"
            + "CREATE TABLE dbo.Child (Id INT NOT NULL PRIMARY KEY, ParentId INT NOT NULL);\nGO\n" + sql);
        var catalog = SilentScan.Core.Catalog.CatalogBuilder.Build([result]);

        var findings = QueryAntiPatternScanner.Scan(result, catalog);

        Assert.Equal(fires, findings.Any(f => f.Kind == kind));
    }

    [Theory]
    [InlineData("IF @cnt > 0 SELECT 1; PRINT 'rows: ' + CAST(@cnt AS VARCHAR(10));")]
    [InlineData("IF @cnt > 0 PRINT @cnt;")]
    [InlineData("IF @cnt > 0 BEGIN SELECT 1; END ELSE BEGIN RAISERROR('n=%d', 16, 1, @cnt); END")]
    [InlineData("IF @cnt = 0 SELECT 1; SELECT @cnt AS Total;")]
    public void CountStarComparedToZeroButReadAgainLater_NeverFires(string rest)
    {
        var findings = Scan($"DECLARE @cnt INT; SELECT @cnt = COUNT(*) FROM dbo.Big; {rest}");

        Assert.DoesNotContain(findings, f => f.Kind == QueryAntiPatternFindingKind.CountStarVariableExistenceCheck);
    }

    [Fact]
    public void CountStarComparedToZeroAndOnlyReassignedLater_Fires()
    {
        var findings = Scan(
            "DECLARE @cnt INT; SELECT @cnt = COUNT(*) FROM dbo.Big; IF @cnt > 0 SELECT 1; SELECT @cnt = 5;");

        Assert.Single(findings, f => f.Kind == QueryAntiPatternFindingKind.CountStarVariableExistenceCheck);
    }

    [Theory]
    [InlineData("IF @cnt > 0 SELECT 1; SET @cnt = 7; PRINT @cnt;")]
    [InlineData("IF @cnt > 0 SELECT 1; SELECT @cnt = COUNT(*) FROM dbo.Big WHERE Col = 'y'; PRINT @cnt;")]
    public void CountStarOverwrittenUnconditionallyBeforeItsNextRead_Fires(string rest)
    {
        var findings = Scan($"DECLARE @cnt INT; SELECT @cnt = COUNT(*) FROM dbo.Big; {rest}");

        Assert.Single(findings, f => f.Kind == QueryAntiPatternFindingKind.CountStarVariableExistenceCheck);
    }

    [Theory]
    [InlineData("IF @cnt > 0 SELECT 1; SET @cnt += 1; PRINT @cnt;")]
    [InlineData("IF @cnt > 0 SELECT 1; SELECT @cnt = COUNT(*) FROM dbo.Big WHERE Col = 'y' HAVING COUNT(*) > 0; PRINT @cnt;")]
    [InlineData("IF @cnt > 0 SELECT 1; SELECT @cnt = Id FROM dbo.Big; PRINT @cnt;")]
    [InlineData("IF @cnt > 0 SELECT 1; again: PRINT @cnt; SET @cnt = 7; GOTO again;")]
    [InlineData("IF @cnt > 0 SELECT 1; BEGIN TRY SET @cnt = 1 / 0; END TRY BEGIN CATCH PRINT @cnt; END CATCH")]
    public void CountStarThatMayStillBeReadAfterALaterAssignment_NeverFires(string rest)
    {
        var findings = Scan($"DECLARE @cnt INT; SELECT @cnt = COUNT(*) FROM dbo.Big; {rest}");

        Assert.DoesNotContain(findings, f => f.Kind == QueryAntiPatternFindingKind.CountStarVariableExistenceCheck);
    }

    [Theory]
    [InlineData("IF @cnt > 0 SELECT 1; PRINT @cnt; SET @cnt = 0;")]
    [InlineData("IF @cnt > 0 SELECT 1; IF 1 = 1 SET @cnt = 0; PRINT @cnt;")]
    [InlineData("IF @cnt > 0 SELECT 1; SET @cnt = @cnt + 1; PRINT @cnt;")]
    public void CountStarReadBeforeAnUnconditionalOverwriteOrOverwrittenOnlyConditionally_NeverFires(string rest)
    {
        var findings = Scan($"DECLARE @cnt INT; SELECT @cnt = COUNT(*) FROM dbo.Big; {rest}");

        Assert.DoesNotContain(findings, f => f.Kind == QueryAntiPatternFindingKind.CountStarVariableExistenceCheck);
    }
}
