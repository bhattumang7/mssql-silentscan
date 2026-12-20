using SilentScan.Core.Catalog;
using SilentScan.Core.Lineage;
using SilentScan.Core.Parsing;
using SilentScan.Core.Predicates;

namespace SilentScan.Tests.Predicates;

public sealed class ScalarUdfScannerTests
{
    private static IReadOnlyList<ScalarUdfFinding> ScanSql(string sql, int? compatibilityLevel = null, bool? engineIsInlineable = null, bool inliningSwitchedOff = false)
    {
        var result = SqlScriptParser.ParseText("test.sql", sql);
        Assert.False(result.HasErrors, string.Join("; ", result.Errors.Select(e => e.Message)));

        var catalog = CatalogBuilder.Build([result]);
        catalog.CompatibilityLevel = compatibilityLevel;
        if (inliningSwitchedOff)
        {
            catalog.DisabledScopedConfigurations.Add("TSQL_SCALAR_UDF_INLINING");
        }

        if (engineIsInlineable is { } inlineable)
        {
            catalog.TryGetScalarUdfInfo("dbo.fn_Compute", out var info);
            catalog.AddScalarUdfInfo("dbo.fn_Compute", info! with { EngineIsInlineable = inlineable });
        }

        var (views, _) = ViewDefinitionExtractor.Extract([result], catalog.DefaultCollation, catalog.TypeAliases);
        var scalarUdfMap = ScalarUdfMap.Build(views, catalog);
        return ScalarUdfScanner.Scan(result, catalog, scalarUdfMap);
    }

    private const string ComputeFunctionAndTable = """
        CREATE FUNCTION dbo.fn_Compute(@x INT) RETURNS INT AS BEGIN RETURN @x + 1; END;
        GO
        CREATE TABLE dbo.T (Id INT NOT NULL);
        GO

        """;

    [Theory]
    [InlineData("SELECT Id FROM dbo.T WHERE dbo.fn_Compute(Id) = 1;")]
    [InlineData("SELECT dbo.fn_Compute(Id) FROM dbo.T;")]
    public void EngineInlineableFunctionAtCompat150_NeverFires(string statement)
    {
        var findings = ScanSql(ComputeFunctionAndTable + statement, compatibilityLevel: 150, engineIsInlineable: true);

        Assert.Empty(findings);
    }

    [Fact]
    public void EngineInlineableFunctionWithInliningSwitchedOffForTheDatabase_StillFires()
    {
        var findings = ScanSql(
            ComputeFunctionAndTable + "SELECT Id FROM dbo.T WHERE dbo.fn_Compute(Id) = 1;",
            compatibilityLevel: 160, engineIsInlineable: true, inliningSwitchedOff: true);

        var finding = Assert.Single(findings);
        Assert.Equal(ScalarUdfInlineability.NotInlineable, finding.Inlineability);
    }

    [Fact]
    public void EngineInlineableFunctionReferencedMoreThanOneHundredTimesInOneStatement_StillFires()
    {
        var columns = string.Join(", ", Enumerable.Range(0, 101).Select(i => $"dbo.fn_Compute(Id + {i}) AS C{i}"));

        var findings = ScanSql(
            ComputeFunctionAndTable + $"SELECT {columns} FROM dbo.T;",
            compatibilityLevel: 160, engineIsInlineable: true);

        Assert.NotEmpty(findings);
    }

    [Fact]
    public void EngineInlineableFunctionReferencedOneHundredTimesInOneStatement_NeverFires()
    {
        var columns = string.Join(", ", Enumerable.Range(0, 100).Select(i => $"dbo.fn_Compute(Id + {i}) AS C{i}"));

        var findings = ScanSql(
            ComputeFunctionAndTable + $"SELECT {columns} FROM dbo.T;",
            compatibilityLevel: 160, engineIsInlineable: true);

        Assert.Empty(findings);
    }

    [Theory]
    [InlineData("DISABLE_TSQL_SCALAR_UDF_INLINING")]
    [InlineData("QUERY_OPTIMIZER_COMPATIBILITY_LEVEL_140")]
    public void EngineInlineableFunctionWithInliningDisablingHint_StillFires(string hint)
    {
        var findings = ScanSql(
            ComputeFunctionAndTable + $"SELECT Id FROM dbo.T WHERE dbo.fn_Compute(Id) = 1 OPTION (USE HINT('{hint}'));",
            compatibilityLevel: 150, engineIsInlineable: true);

        Assert.Single(findings);
    }

    [Fact]
    public void EngineInlineableFunctionWithCompat150Hint_NeverFires()
    {
        var findings = ScanSql(
            ComputeFunctionAndTable + "SELECT Id FROM dbo.T WHERE dbo.fn_Compute(Id) = 1 OPTION (USE HINT('QUERY_OPTIMIZER_COMPATIBILITY_LEVEL_150'));",
            compatibilityLevel: 150, engineIsInlineable: true);

        Assert.Empty(findings);
    }

    [Fact]
    public void EngineNonInlineableFunctionAtCompat150_StillFires()
    {
        var findings = ScanSql(
            ComputeFunctionAndTable + "SELECT Id FROM dbo.T WHERE dbo.fn_Compute(Id) = 1;",
            compatibilityLevel: 150, engineIsInlineable: false);

        Assert.Single(findings);
    }

    [Fact]
    public void ScalarUdfInWhereClause_FiresPredicateInvocation()
    {
        var findings = ScanSql("""
            CREATE FUNCTION dbo.fn_IsActive(@x INT) RETURNS BIT AS BEGIN RETURN 1; END;
            GO
            CREATE TABLE dbo.T (Id INT NOT NULL);
            GO
            SELECT Id FROM dbo.T WHERE dbo.fn_IsActive(Id) = 1;
            """);

        var finding = Assert.Single(findings);
        Assert.Equal(ScalarUdfFindingKind.PredicateInvocation, finding.Kind);
        Assert.Equal(ScalarUdfContext.Where, finding.Context);
        Assert.Equal("dbo.fn_IsActive", finding.FunctionQualifiedName);
    }

    [Fact]
    public void BuiltInFunctionInWhereClause_NeverFires()
    {
        var findings = ScanSql("""
            CREATE TABLE dbo.T (Id INT NOT NULL, Notes VARCHAR(50) NOT NULL);
            GO
            SELECT Id FROM dbo.T WHERE UPPER(Notes) = 'X';
            """);

        Assert.Empty(findings);
    }

    [Fact]
    public void UnregisteredTwoPartCall_NeverFires()
    {

        var findings = ScanSql("""
            CREATE TABLE dbo.T (Id INT NOT NULL);
            GO
            SELECT Id FROM dbo.T WHERE dbo.fn_Unknown(Id) = 1;
            """);

        Assert.Empty(findings);
    }

    [Fact]
    public void ScalarUdfInJoinOn_FiresPredicateInvocationWithJoinOnContext()
    {
        var findings = ScanSql("""
            CREATE FUNCTION dbo.fn_Match(@x INT, @y INT) RETURNS BIT AS BEGIN RETURN 1; END;
            GO
            CREATE TABLE dbo.A (Id INT NOT NULL);
            GO
            CREATE TABLE dbo.B (Id INT NOT NULL);
            GO
            SELECT a.Id FROM dbo.A a JOIN dbo.B b ON dbo.fn_Match(a.Id, b.Id) = 1;
            """);

        var finding = Assert.Single(findings);
        Assert.Equal(ScalarUdfFindingKind.PredicateInvocation, finding.Kind);
        Assert.Equal(ScalarUdfContext.JoinOn, finding.Context);
    }

    [Fact]
    public void ScalarUdfInSelectList_FiresProjectionInvocationWithSelectListContext()
    {
        var findings = ScanSql("""
            CREATE FUNCTION dbo.fn_Compute(@x INT) RETURNS INT AS BEGIN RETURN @x + 1; END;
            GO
            CREATE TABLE dbo.T (Id INT NOT NULL);
            GO
            SELECT Id, dbo.fn_Compute(Id) AS Computed FROM dbo.T;
            """);

        var finding = Assert.Single(findings);
        Assert.Equal(ScalarUdfFindingKind.ProjectionInvocation, finding.Kind);
        Assert.Equal(ScalarUdfContext.SelectList, finding.Context);
    }

    [Fact]
    public void ScalarUdfInOrderBy_FiresProjectionInvocationWithOrderByContext()
    {
        var findings = ScanSql("""
            CREATE FUNCTION dbo.fn_Compute(@x INT) RETURNS INT AS BEGIN RETURN @x + 1; END;
            GO
            CREATE TABLE dbo.T (Id INT NOT NULL);
            GO
            SELECT Id FROM dbo.T ORDER BY dbo.fn_Compute(Id);
            """);

        var finding = Assert.Single(findings);
        Assert.Equal(ScalarUdfContext.OrderBy, finding.Context);
    }

    [Fact]
    public void ScalarUdfInGroupBy_FiresProjectionInvocationWithGroupByContext()
    {
        var findings = ScanSql("""
            CREATE FUNCTION dbo.fn_Bucket(@x INT) RETURNS INT AS BEGIN RETURN @x / 10; END;
            GO
            CREATE TABLE dbo.T (Id INT NOT NULL);
            GO
            SELECT dbo.fn_Bucket(Id) FROM dbo.T GROUP BY dbo.fn_Bucket(Id);
            """);

        Assert.Contains(findings, f => f.Context == ScalarUdfContext.GroupBy);
    }

    [Fact]
    public void ScalarUdfInHaving_FiresPredicateInvocationWithHavingContext()
    {
        var findings = ScanSql("""
            CREATE FUNCTION dbo.fn_Threshold(@x INT) RETURNS BIT AS BEGIN RETURN 1; END;
            GO
            CREATE TABLE dbo.T (Id INT NOT NULL);
            GO
            SELECT COUNT(*) FROM dbo.T GROUP BY Id HAVING dbo.fn_Threshold(Id) = 1;
            """);

        Assert.Contains(findings, f => f.Kind == ScalarUdfFindingKind.PredicateInvocation && f.Context == ScalarUdfContext.Having);
    }

    [Fact]
    public void ScalarUdfInSetAssignment_FiresProjectionInvocationWithSetAssignmentContext()
    {
        var findings = ScanSql("""
            CREATE FUNCTION dbo.fn_Compute(@x INT) RETURNS INT AS BEGIN RETURN @x + 1; END;
            GO
            CREATE TABLE dbo.T (Id INT NOT NULL, Value INT NOT NULL);
            GO
            UPDATE dbo.T SET Value = dbo.fn_Compute(Id);
            """);

        var finding = Assert.Single(findings);
        Assert.Equal(ScalarUdfContext.SetAssignment, finding.Context);
    }

    [Fact]
    public void ScalarUdfInVariableAssignment_FiresProjectionInvocationWithVariableAssignmentContext()
    {
        var findings = ScanSql("""
            CREATE FUNCTION dbo.fn_Compute(@x INT) RETURNS INT AS BEGIN RETURN @x + 1; END;
            GO
            CREATE TABLE dbo.T (Id INT NOT NULL);
            GO
            DECLARE @v INT;
            SELECT @v = dbo.fn_Compute(Id) FROM dbo.T;
            """);

        var finding = Assert.Single(findings);
        Assert.Equal(ScalarUdfContext.VariableAssignment, finding.Context);
    }

    [Theory]
    [InlineData("DECLARE @v INT; SET @v = dbo.fn_Compute(1);")]
    [InlineData("DECLARE @v INT; SELECT @v = dbo.fn_Compute(1);")]
    [InlineData("DECLARE @v INT = dbo.fn_Compute(1);")]
    [InlineData("DECLARE @t TABLE (A INT); INSERT @t VALUES (dbo.fn_Compute(1));")]
    [InlineData("DECLARE @v INT = 1; IF dbo.fn_Compute(@v) = 2 PRINT 'x';")]
    public void ScalarUdfEvaluatedOncePerExecution_NeverFiresProjectionInvocation(string statement)
    {
        var findings = ScanSql("""
            CREATE FUNCTION dbo.fn_Compute(@x INT) RETURNS INT AS BEGIN RETURN @x + 1; END;
            GO
            """ + "\n" + statement);

        Assert.DoesNotContain(findings, f => f.Kind == ScalarUdfFindingKind.ProjectionInvocation);
    }

    [Theory]
    [InlineData("SELECT 1 WHERE dbo.fn_Compute(1) = 2;")]
    [InlineData("DECLARE @v INT = 1; IF EXISTS (SELECT 1 WHERE dbo.fn_Compute(@v) = 2) PRINT 'x';")]
    public void ScalarUdfInPredicateWithoutRowSource_NeverFiresPredicateInvocation(string statement)
    {
        var findings = ScanSql("""
            CREATE FUNCTION dbo.fn_Compute(@x INT) RETURNS INT AS BEGIN RETURN @x + 1; END;
            GO
            """ + "\n" + statement);

        Assert.DoesNotContain(findings, f => f.Kind == ScalarUdfFindingKind.PredicateInvocation);
    }

    [Theory]
    [InlineData("DECLARE @v INT = 1; SELECT Id FROM dbo.T WHERE dbo.fn_Compute(@v) > 0 AND Id > 0;")]
    [InlineData("DECLARE @v INT = 1; SELECT Id FROM dbo.T WHERE @v < dbo.fn_Compute(GETDATE());")]
    [InlineData("DECLARE @v INT = 1; SELECT a.Id FROM dbo.T a JOIN dbo.T b ON a.Id = b.Id AND dbo.fn_Compute(@v) > 0;")]
    [InlineData("DECLARE @v INT = 1; SELECT Id FROM dbo.T WHERE EXISTS (SELECT 1 FROM dbo.T x WHERE x.Id = 1 AND dbo.fn_Compute(@v) > 0);")]
    [InlineData("DECLARE @v INT = 1; SELECT Id FROM dbo.T WHERE CASE WHEN dbo.fn_Compute(@v) > 0 THEN 1 ELSE 0 END = 1;")]
    public void ScalarUdfInConjunctWithoutAnyColumn_NeverFiresPredicateInvocation(string statement)
    {
        var findings = ScanSql("""
            CREATE FUNCTION dbo.fn_Compute(@x INT) RETURNS INT AS BEGIN RETURN @x + 1; END;
            GO
            CREATE TABLE dbo.T (Id INT NOT NULL);
            GO
            """ + "\n" + statement);

        Assert.DoesNotContain(findings, f => f.Kind == ScalarUdfFindingKind.PredicateInvocation);
    }

    [Theory]
    [InlineData("DECLARE @v INT = 1; SELECT Id FROM dbo.T WHERE Id < dbo.fn_Compute(@v);")]
    [InlineData("DECLARE @v INT = 1; SELECT Id FROM dbo.T WHERE Id = 1 OR dbo.fn_Compute(@v) > 1;")]
    [InlineData("DECLARE @v INT = 1; SELECT a.Id FROM dbo.T a JOIN dbo.T b ON a.Id < dbo.fn_Compute(@v);")]
    public void ScalarUdfInConjunctWithAColumn_StillFiresPredicateInvocation(string statement)
    {
        var findings = ScanSql("""
            CREATE FUNCTION dbo.fn_Compute(@x INT) RETURNS INT AS BEGIN RETURN @x + 1; END;
            GO
            CREATE TABLE dbo.T (Id INT NOT NULL);
            GO
            """ + "\n" + statement);

        Assert.Contains(findings, f => f.Kind == ScalarUdfFindingKind.PredicateInvocation);
    }

    private const string UniqueKeyDdl = """
        CREATE FUNCTION dbo.fn_Compute(@x INT) RETURNS INT AS BEGIN RETURN @x + 1; END;
        GO
        CREATE FUNCTION dbo.fn_Text(@x INT) RETURNS NVARCHAR(20) AS BEGIN RETURN CAST(@x AS NVARCHAR(20)); END;
        GO
        CREATE TABLE dbo.K (Id INT NOT NULL PRIMARY KEY, V INT NOT NULL);
        GO
        CREATE TABLE dbo.U (Id INT NOT NULL, V INT NOT NULL);
        CREATE UNIQUE INDEX ux_U ON dbo.U (Id);
        GO
        CREATE TABLE dbo.F (Id INT NOT NULL, V INT NOT NULL);
        CREATE UNIQUE INDEX ux_F ON dbo.F (Id) WHERE V > 0;
        GO
        CREATE TABLE dbo.C (A INT NOT NULL, B INT NOT NULL, PRIMARY KEY (A, B));
        GO
        CREATE TABLE dbo.S (Code VARCHAR(20) NOT NULL PRIMARY KEY, V INT NOT NULL);
        GO
        CREATE TABLE dbo.N (Id INT NOT NULL, V INT NOT NULL);
        GO
        """;

    [Theory]
    [InlineData("DECLARE @v INT = 1; SELECT V FROM dbo.K WHERE Id = dbo.fn_Compute(@v);")]
    [InlineData("DECLARE @v INT = 1; SELECT V FROM dbo.K WHERE dbo.fn_Compute(@v) = Id;")]
    [InlineData("DECLARE @v INT = 1; SELECT V FROM dbo.K WHERE V > 0 AND Id = dbo.fn_Compute(@v);")]
    [InlineData("DECLARE @v INT = 1; SELECT V FROM dbo.U WHERE Id = dbo.fn_Compute(@v);")]
    [InlineData("DECLARE @v INT = 1; SELECT V FROM dbo.C WHERE A = dbo.fn_Compute(@v);")]
    [InlineData("DECLARE @v INT = 1; SELECT x.V FROM dbo.K AS x WHERE x.Id = dbo.fn_Compute(@v);")]
    [InlineData("DECLARE @v INT = 1; UPDATE dbo.K SET V = 0 WHERE Id = dbo.fn_Compute(@v);")]
    [InlineData("DECLARE @v INT = 1; DELETE dbo.K WHERE Id = dbo.fn_Compute(@v);")]
    public void ScalarUdfAsEqualityBoundOnSingleColumnUniqueKey_NeverFiresPredicateInvocation(string statement)
    {
        var findings = ScanSql(UniqueKeyDdl + "\n" + statement);

        Assert.DoesNotContain(findings, f => f.Kind == ScalarUdfFindingKind.PredicateInvocation);
    }

    [Theory]
    [InlineData("DECLARE @v INT = 1; SELECT V FROM dbo.N WHERE Id = dbo.fn_Compute(@v);")]
    [InlineData("DECLARE @v INT = 1; SELECT V FROM dbo.F WHERE Id = dbo.fn_Compute(@v);")]
    [InlineData("DECLARE @v INT = 1; SELECT V FROM dbo.K WHERE Id > dbo.fn_Compute(@v);")]
    [InlineData("DECLARE @v INT = 1; SELECT V FROM dbo.K WHERE Id = dbo.fn_Compute(V);")]
    [InlineData("DECLARE @v INT = 1; SELECT V FROM dbo.K WHERE Id = dbo.fn_Compute(@v) OR V = 5;")]
    [InlineData("DECLARE @v INT = 1; SELECT V FROM dbo.K WHERE Id = dbo.fn_Compute(@v) + V;")]
    [InlineData("DECLARE @v INT = 1; SELECT V FROM dbo.K WHERE V = dbo.fn_Compute(@v);")]
    [InlineData("DECLARE @v INT = 1; SELECT V FROM dbo.S WHERE Code = dbo.fn_Text(@v);")]
    [InlineData("DECLARE @v INT = 1; SELECT V FROM dbo.K WITH (FORCESCAN) WHERE Id = dbo.fn_Compute(@v);")]
    [InlineData("DECLARE @v INT = 1; SELECT V FROM dbo.K WITH (INDEX(0)) WHERE Id = dbo.fn_Compute(@v);")]
    public void ScalarUdfInEqualityWithoutASingleColumnUniqueKeySeek_StillFiresPredicateInvocation(string statement)
    {
        var findings = ScanSql(UniqueKeyDdl + "\n" + statement);

        Assert.Contains(findings, f => f.Kind == ScalarUdfFindingKind.PredicateInvocation);
    }

    [Fact]
    public void ScalarUdfInUncorrelatedTableFunctionArgument_NeverFiresProjectionInvocation()
    {
        var findings = ScanSql("""
            CREATE FUNCTION dbo.fn_Compute(@x INT) RETURNS INT AS BEGIN RETURN @x + 1; END;
            GO
            CREATE FUNCTION dbo.Wrap(@x INT) RETURNS TABLE AS RETURN SELECT @x AS V;
            GO
            DECLARE @v INT = 1;
            SELECT w.V FROM dbo.Wrap(dbo.fn_Compute(@v)) w;
            """);

        Assert.DoesNotContain(findings, f => f.Kind == ScalarUdfFindingKind.ProjectionInvocation);
    }

    [Fact]
    public void ScalarUdfInCrossApplyTableFunctionArgument_FiresProjectionInvocation()
    {
        var findings = ScanSql("""
            CREATE FUNCTION dbo.fn_Compute(@x INT) RETURNS INT AS BEGIN RETURN @x + 1; END;
            GO
            CREATE FUNCTION dbo.Wrap(@x INT) RETURNS TABLE AS RETURN SELECT @x AS V;
            GO
            CREATE TABLE dbo.T (Id INT NOT NULL);
            GO
            SELECT w.V FROM dbo.T t CROSS APPLY dbo.Wrap(dbo.fn_Compute(t.Id)) w;
            """);

        Assert.Single(findings, f => f.Kind == ScalarUdfFindingKind.ProjectionInvocation);
    }

    [Fact]
    public void ScalarUdfInScalarSubqueryWithFromInsideVariableAssignment_FiresProjectionInvocation()
    {
        var findings = ScanSql("""
            CREATE FUNCTION dbo.fn_Compute(@x INT) RETURNS INT AS BEGIN RETURN @x + 1; END;
            GO
            CREATE TABLE dbo.T (Id INT NOT NULL);
            GO
            DECLARE @v INT;
            SET @v = (SELECT MAX(dbo.fn_Compute(Id)) FROM dbo.T);
            """);

        Assert.Single(findings, f => f.Kind == ScalarUdfFindingKind.ProjectionInvocation);
    }

    [Fact]
    public void UdfCallNestedInsideAnotherUdfCallArguments_ReportsOutermostOnly()
    {
        var findings = ScanSql("""
            CREATE FUNCTION dbo.fn_Inner(@x INT) RETURNS INT AS BEGIN RETURN @x + 1; END;
            GO
            CREATE FUNCTION dbo.fn_Outer(@x INT) RETURNS INT AS BEGIN RETURN @x * 2; END;
            GO
            CREATE TABLE dbo.T (Id INT NOT NULL);
            GO
            SELECT dbo.fn_Outer(dbo.fn_Inner(Id)) FROM dbo.T;
            """);

        var finding = Assert.Single(findings);
        Assert.Equal("dbo.fn_Outer", finding.FunctionQualifiedName);
    }

    [Fact]
    public void NestedUnderView_FiresWithDepthAndOrigin()
    {
        var findings = ScanSql("""
            CREATE FUNCTION dbo.fn_Compute(@x INT) RETURNS INT AS BEGIN RETURN @x + 1; END;
            GO
            CREATE TABLE dbo.T (Id INT NOT NULL);
            GO
            CREATE VIEW dbo.vw_Computed AS SELECT Id, dbo.fn_Compute(Id) AS Computed FROM dbo.T;
            GO
            SELECT Computed FROM dbo.vw_Computed;
            """);

        var nested = Assert.Single(findings, f => f.Kind == ScalarUdfFindingKind.NestedUnderViewOrTvf);
        Assert.Equal("dbo.fn_Compute", nested.FunctionQualifiedName);
        Assert.Equal("dbo.vw_Computed", nested.ReferencedObjectQualifiedName);
        Assert.Equal(1, nested.Depth);

        Assert.Contains(findings, f => f.Kind == ScalarUdfFindingKind.ProjectionInvocation);
    }

    [Fact]
    public void CallWithAllLiteralArgumentsOnNonSchemaBoundFunction_FlagsConstantArgumentsNotFolded()
    {
        var findings = ScanSql("""
            CREATE FUNCTION dbo.fn_Compute(@x INT) RETURNS INT AS BEGIN RETURN @x + 1; END;
            GO
            CREATE TABLE dbo.T (Id INT NOT NULL);
            GO
            SELECT dbo.fn_Compute(5) FROM dbo.T;
            """);

        var finding = Assert.Single(findings);
        Assert.True(finding.ConstantArgumentsNotFolded);
    }

    [Fact]
    public void CallWithAllLiteralArgumentsOnSchemaBoundFunction_IsEvaluatedOnceAndNotReported()
    {
        var findings = ScanSql("""
            CREATE FUNCTION dbo.fn_Compute(@x INT) RETURNS INT WITH SCHEMABINDING AS BEGIN RETURN @x + 1; END;
            GO
            CREATE TABLE dbo.T (Id INT NOT NULL);
            GO
            SELECT dbo.fn_Compute(5) FROM dbo.T;
            """);

        Assert.Empty(findings);
    }

    [Fact]
    public void FunctionUsingGetDate_ReportsNotInlineableWithBlockerReason()
    {
        var findings = ScanSql("""
            CREATE FUNCTION dbo.fn_Now(@x INT) RETURNS DATETIME AS BEGIN RETURN GETDATE(); END;
            GO
            CREATE TABLE dbo.T (Id INT NOT NULL);
            GO
            SELECT dbo.fn_Now(Id) FROM dbo.T;
            """);

        var finding = Assert.Single(findings);
        Assert.Equal(ScalarUdfInlineability.NotInlineable, finding.Inlineability);
        Assert.Contains("GETDATE", finding.InlineabilityBlocker, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void FunctionUsingGoto_ReportsNotInlineableWithBlockerReason()
    {
        var findings = ScanSql("""
            CREATE FUNCTION dbo.fn_Goto(@x INT) RETURNS INT AS
            BEGIN
                DECLARE @v INT = @x;
                IF @v IS NULL
                BEGIN
                    GOTO DONE;
                END
                SET @v = @v + 1;
                DONE:
                RETURN @v;
            END;
            GO
            CREATE TABLE dbo.T (Id INT NOT NULL);
            GO
            SELECT dbo.fn_Goto(Id) FROM dbo.T;
            """);

        var finding = Assert.Single(findings);
        Assert.Equal(ScalarUdfInlineability.NotInlineable, finding.Inlineability);
        Assert.Contains("GOTO", finding.InlineabilityBlocker, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void FunctionWithSelectAccumulatorAssignment_ReportsNotInlineableWithBlockerReason()
    {
        var findings = ScanSql("""
            CREATE FUNCTION dbo.fn_Accum(@x INT) RETURNS VARCHAR(200) AS
            BEGIN
                DECLARE @s VARCHAR(200) = '';
                SELECT @s = COALESCE(@s + ',', '') + CAST(Val AS VARCHAR(20))
                FROM dbo.Source
                WHERE OwnerId = @x;
                RETURN @s;
            END;
            GO
            CREATE TABLE dbo.Source (OwnerId INT NOT NULL, Val INT NOT NULL);
            GO
            CREATE TABLE dbo.T (Id INT NOT NULL);
            GO
            SELECT dbo.fn_Accum(Id) FROM dbo.T;
            """);

        var finding = Assert.Single(findings);
        Assert.Equal(ScalarUdfInlineability.NotInlineable, finding.Inlineability);
        Assert.Contains("accumulator", finding.InlineabilityBlocker, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void FunctionWithPlainSelectAssignmentFromTable_DoesNotFlagAccumulatorBlocker()
    {
        var findings = ScanSql("""
            CREATE FUNCTION dbo.fn_PlainSelect(@x INT) RETURNS INT AS
            BEGIN
                DECLARE @v INT;
                SELECT @v = Val FROM dbo.Source WHERE OwnerId = @x;
                RETURN @v;
            END;
            GO
            CREATE TABLE dbo.Source (OwnerId INT NOT NULL, Val INT NOT NULL);
            GO
            CREATE TABLE dbo.T (Id INT NOT NULL);
            GO
            SELECT dbo.fn_PlainSelect(Id) FROM dbo.T;
            """);

        var finding = Assert.Single(findings);
        Assert.Equal(ScalarUdfInlineability.Unknown, finding.Inlineability);
    }

    [Fact]
    public void CleanFunctionBody_ReportsUnknownInlineabilityNeverInlineable()
    {
        var findings = ScanSql("""
            CREATE FUNCTION dbo.fn_Compute(@x INT) RETURNS INT AS BEGIN RETURN @x + 1; END;
            GO
            CREATE TABLE dbo.T (Id INT NOT NULL);
            GO
            SELECT dbo.fn_Compute(Id) FROM dbo.T;
            """);

        var finding = Assert.Single(findings);
        Assert.Equal(ScalarUdfInlineability.Unknown, finding.Inlineability);
    }

    [Fact]
    public void ClrScalarUdf_AlwaysReportsNotInlineable()
    {
        var findings = ScanSql("""
            CREATE FUNCTION dbo.fn_Clr(@x INT) RETURNS INT EXTERNAL NAME [Asm].[Cls].[Method];
            GO
            CREATE TABLE dbo.T (Id INT NOT NULL);
            GO
            SELECT dbo.fn_Clr(Id) FROM dbo.T;
            """);

        var finding = Assert.Single(findings);
        Assert.Equal(ScalarUdfKind.Clr, finding.UdfKind);
        Assert.Equal(ScalarUdfInlineability.NotInlineable, finding.Inlineability);
    }

    [Fact]
    public void CleanFunctionBody_AtCompatibilityLevel140_ReportsNotInlineableCompatBlocker()
    {
        var findings = ScanSql(
            """
            CREATE FUNCTION dbo.fn_Compute(@x INT) RETURNS INT AS BEGIN RETURN @x + 1; END;
            GO
            CREATE TABLE dbo.T (Id INT NOT NULL);
            GO
            SELECT dbo.fn_Compute(Id) FROM dbo.T;
            """,
            compatibilityLevel: 140);

        var finding = Assert.Single(findings);
        Assert.Equal(ScalarUdfInlineability.NotInlineable, finding.Inlineability);
        Assert.Contains("140", finding.InlineabilityBlocker);
    }

    [Fact]
    public void CleanFunctionBody_AtCompatibilityLevel150_ReportsUnknownInlineability()
    {
        var findings = ScanSql(
            """
            CREATE FUNCTION dbo.fn_Compute(@x INT) RETURNS INT AS BEGIN RETURN @x + 1; END;
            GO
            CREATE TABLE dbo.T (Id INT NOT NULL);
            GO
            SELECT dbo.fn_Compute(Id) FROM dbo.T;
            """,
            compatibilityLevel: 150);

        var finding = Assert.Single(findings);
        Assert.Equal(ScalarUdfInlineability.Unknown, finding.Inlineability);
    }

    [Fact]
    public void FunctionReferencingFiftyTables_ReportsNotInlineableTableLimitBlocker()
    {
        var subqueries = string.Concat(Enumerable.Range(0, 50).Select(_ => " + (SELECT v FROM dbo.Source)"));
        var findings = ScanSql(
            $"""
            CREATE FUNCTION dbo.fn_ManyTables(@x INT) RETURNS INT AS BEGIN RETURN @x{subqueries}; END;
            GO
            CREATE TABLE dbo.Source (v INT NOT NULL);
            GO
            CREATE TABLE dbo.T (Id INT NOT NULL);
            GO
            SELECT dbo.fn_ManyTables(Id) FROM dbo.T;
            """,
            compatibilityLevel: 150);

        var finding = Assert.Single(findings, f => f.FunctionQualifiedName == "dbo.fn_ManyTables");
        Assert.Equal(ScalarUdfInlineability.NotInlineable, finding.Inlineability);
        Assert.Contains("50", finding.InlineabilityBlocker!);
        Assert.Contains("49", finding.InlineabilityBlocker!);
    }

    [Fact]
    public void FunctionReferencingFortyNineTables_DoesNotFlagTableLimitBlocker()
    {
        var subqueries = string.Concat(Enumerable.Range(0, 49).Select(_ => " + (SELECT v FROM dbo.Source)"));
        var findings = ScanSql(
            $"""
            CREATE FUNCTION dbo.fn_ManyTables(@x INT) RETURNS INT AS BEGIN RETURN @x{subqueries}; END;
            GO
            CREATE TABLE dbo.Source (v INT NOT NULL);
            GO
            CREATE TABLE dbo.T (Id INT NOT NULL);
            GO
            SELECT dbo.fn_ManyTables(Id) FROM dbo.T;
            """,
            compatibilityLevel: 150);

        var finding = Assert.Single(findings, f => f.FunctionQualifiedName == "dbo.fn_ManyTables");
        Assert.Equal(ScalarUdfInlineability.Unknown, finding.Inlineability);
    }

    [Fact]
    public void InlineableUdfCalledViaSynonym_IsFlaggedAsNotInlineable()
    {
        var findings = ScanSql(
            """
            CREATE FUNCTION dbo.fn_Compute(@x INT) RETURNS INT WITH SCHEMABINDING AS BEGIN RETURN @x + 1; END;
            GO
            CREATE SYNONYM dbo.syn_Compute FOR dbo.fn_Compute;
            GO
            CREATE TABLE dbo.T (Id INT NOT NULL);
            GO
            SELECT dbo.syn_Compute(Id) FROM dbo.T;
            """,
            compatibilityLevel: 160,
            engineIsInlineable: true);

        var finding = Assert.Single(findings, f => f.FunctionQualifiedName == "dbo.fn_Compute");
        Assert.Equal(ScalarUdfInlineability.NotInlineable, finding.Inlineability);
        Assert.Contains("synonym", finding.InlineabilityBlocker!, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void InlineableUdfWithHierarchyIdArgument_IsFlaggedAsNotInlineable()
    {
        var findings = ScanSql(
            """
            CREATE FUNCTION dbo.fn_Compute(@h HIERARCHYID) RETURNS INT WITH SCHEMABINDING AS BEGIN RETURN 1; END;
            GO
            CREATE TABLE dbo.T (Id INT NOT NULL, Node HIERARCHYID NOT NULL);
            GO
            SELECT dbo.fn_Compute(Node) FROM dbo.T;
            """,
            compatibilityLevel: 160,
            engineIsInlineable: true);

        var finding = Assert.Single(findings, f => f.FunctionQualifiedName == "dbo.fn_Compute");
        Assert.Equal(ScalarUdfInlineability.NotInlineable, finding.Inlineability);
        Assert.Contains("hierarchyid", finding.InlineabilityBlocker!, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void Batch8FroidBlockers_TempdbTable_Partition_TemporalVar_SelectDistinctMultiVar_And_StatementWithQuery_AreNotInlineable()
    {
        var tempdbFindings = ScanSql("""
            CREATE FUNCTION dbo.fn_TempDb(@x INT) RETURNS INT AS BEGIN RETURN (SELECT TOP 1 Id FROM tempdb.dbo.PermT); END;
            GO
            CREATE TABLE dbo.T (Id INT NOT NULL);
            GO
            SELECT dbo.fn_TempDb(Id) FROM dbo.T;
            """, compatibilityLevel: 160);
        Assert.Equal(ScalarUdfInlineability.NotInlineable, Assert.Single(tempdbFindings).Inlineability);

        var partFindings = ScanSql("""
            CREATE FUNCTION dbo.fn_Part(@x INT) RETURNS INT AS BEGIN RETURN $PARTITION.PF(@x); END;
            GO
            CREATE TABLE dbo.T (Id INT NOT NULL);
            GO
            SELECT dbo.fn_Part(Id) FROM dbo.T;
            """, compatibilityLevel: 160);
        Assert.Equal(ScalarUdfInlineability.NotInlineable, Assert.Single(partFindings).Inlineability);

        var temporalFindings = ScanSql("""
            CREATE FUNCTION dbo.fn_Temp(@d DATETIME2) RETURNS INT AS BEGIN RETURN (SELECT TOP 1 Id FROM dbo.Hist FOR SYSTEM_TIME AS OF @d); END;
            GO
            CREATE TABLE dbo.T (Id INT NOT NULL, D DATETIME2 NOT NULL);
            GO
            SELECT dbo.fn_Temp(D) FROM dbo.T;
            """, compatibilityLevel: 160);
        Assert.Equal(ScalarUdfInlineability.NotInlineable, Assert.Single(temporalFindings).Inlineability);

        var distinctFindings = ScanSql("""
            CREATE FUNCTION dbo.fn_Dist(@x INT) RETURNS INT AS BEGIN DECLARE @a INT, @b INT; SELECT DISTINCT @a = Id, @b = Id FROM dbo.Source WHERE Id = @x; RETURN @a; END;
            GO
            CREATE TABLE dbo.Source (Id INT NOT NULL);
            CREATE TABLE dbo.T (Id INT NOT NULL);
            GO
            SELECT dbo.fn_Dist(Id) FROM dbo.T;
            """, compatibilityLevel: 160);
        Assert.Equal(ScalarUdfInlineability.NotInlineable, Assert.Single(distinctFindings).Inlineability);

        var stmtQueryFindings = ScanSql("""
            CREATE FUNCTION dbo.fn_Compute(@x INT) RETURNS INT WITH SCHEMABINDING AS BEGIN RETURN @x + 1; END;
            GO
            CREATE TABLE dbo.T (Id INT NOT NULL);
            GO
            IF (SELECT TOP 1 Id FROM dbo.T WHERE dbo.fn_Compute(Id) = 2) = 1 SELECT 1;
            """, compatibilityLevel: 160, engineIsInlineable: true);
        Assert.Equal(ScalarUdfInlineability.NotInlineable, Assert.Single(stmtQueryFindings).Inlineability);
    }
}
