using Microsoft.SqlServer.TransactSql.ScriptDom;
using SilentScan.Core.Catalog;
using SilentScan.Core.Parsing;
using SilentScan.Core.Predicates;
using SilentScan.Core.Predicates.DynamicSqlValue;
using SilentScan.Core.TypeInference;

namespace SilentScan.Tests.Predicates.DynamicSqlValue;

public sealed class DynamicSqlTransferTests
{
    private const int Cap = 32;
    private const string SourcePath = "test.sql";

    internal static Dictionary<string, SqlTextValue> Run(string sql) => Run(sql, out _, out _);

    private static Dictionary<string, SqlTextValue> Run(string sql, out List<DynamicSqlFinding> findings, out List<DynamicSqlScript> scripts)
    {
        var result = SqlScriptParser.ParseText(SourcePath, sql);
        Assert.False(result.HasErrors, string.Join(';', result.Errors.Select(e => e.Message)));
        var script = Assert.IsType<TSqlScript>(result.Fragment);
        var statements = script.Batches[0].Statements;

        findings = [];
        scripts = [];
        var context = new TransferContext(
            new Dictionary<string, SqlType>(StringComparer.OrdinalIgnoreCase), SourcePath, Cap,
            DynamicSqlScope.None, findings, scripts, []);
        var cfg = new DynamicSqlCfg(SourcePath, Cap, (s, activeGuards) => DynamicSqlTransfer.CompileLeaf(s, activeGuards, context));
        return cfg.Solve(statements, new Dictionary<string, SqlTextValue>(StringComparer.OrdinalIgnoreCase));
    }

    private static string LitText(SqlTextValue value)
    {
        var template = Assert.IsType<SqlTextValue.Template>(value);
        var lit = Assert.IsType<TemplatePiece.Lit>(Assert.Single(template.Pieces));
        return lit.Text;
    }

    internal static string FlattenLitText(SqlTextValue value)
    {
        var template = Assert.IsType<SqlTextValue.Template>(value);
        return string.Concat(template.Pieces.Select(p => Assert.IsType<TemplatePiece.Lit>(p).Text));
    }

    private static string TaintReason(SqlTextValue value) => Assert.IsType<SqlTextValue.Tainted>(value).Reason;

    [Fact]
    public void Declare_WithLiteralInitializer_Folds()
    {
        var result = Run("DECLARE @x NVARCHAR(50) = 'hello';");

        Assert.Equal("hello", LitText(result["@x"]));
        Assert.Equal(new SqlType(SqlTypeCategory.NVarChar, Length: 50), result["@x"].DeclaredType);
    }

    [Theory]
    [InlineData("DECLARE @x VARCHAR(10) = 'abcdefghij' + 'klmnop';", "abcdefghij")]
    [InlineData("DECLARE @x NVARCHAR(4) = N'abcdef';", "abcd")]
    [InlineData("DECLARE @x CHAR(3) = 'abcdef';", "abc")]
    [InlineData("DECLARE @x VARCHAR(10) = 'abc'; SET @x = @x + 'defghijklm';", "abcdefghij")]
    [InlineData("DECLARE @x VARCHAR(10) = 'abc'; SET @x += 'defghijklm';", "abcdefghij")]
    public void AssignmentBeyondTheDeclaredLength_TruncatesTheFoldedText(string sql, string expected)
    {
        var result = Run(sql);

        Assert.Equal(expected, FlattenLitText(result["@x"]));
    }

    [Theory]
    [InlineData("DECLARE @x VARCHAR(MAX) = 'abcdefghij' + 'klmnop';", "abcdefghijklmnop")]
    [InlineData("DECLARE @x VARCHAR(20) = 'abcdefghij' + 'klmnop';", "abcdefghijklmnop")]
    [InlineData("DECLARE @x VARCHAR(10) = 'abcdefghij';", "abcdefghij")]
    public void AssignmentWithinTheDeclaredLength_KeepsTheWholeFoldedText(string sql, string expected)
    {
        var result = Run(sql);

        Assert.Equal(expected, FlattenLitText(result["@x"]));
    }

    [Fact]
    public void Declare_NoInitializer_ProducesUninitializedDeclareHole()
    {
        var result = Run("DECLARE @x NVARCHAR(50);");

        var template = Assert.IsType<SqlTextValue.Template>(result["@x"]);
        var hole = Assert.IsType<TemplatePiece.Hole>(Assert.Single(template.Pieces));
        Assert.Equal(HoleKind.UninitializedDeclare, hole.Kind);
        Assert.Equal(new SqlType(SqlTypeCategory.NVarChar, Length: 50), hole.Type);
    }

    [Fact]
    public void Declare_ExplicitNullInitializer_TreatedSameAsNoInitializer()
    {
        var result = Run("DECLARE @x NVARCHAR(50) = NULL;");

        var template = Assert.IsType<SqlTextValue.Template>(result["@x"]);
        var hole = Assert.IsType<TemplatePiece.Hole>(Assert.Single(template.Pieces));
        Assert.Equal(HoleKind.UninitializedDeclare, hole.Kind);
    }

    [Fact]
    public void Set_SimpleAssignment_Folds()
    {
        var result = Run("DECLARE @x NVARCHAR(50); SET @x = 'value';");

        Assert.Equal("value", LitText(result["@x"]));
    }

    [Fact]
    public void Set_AddEquals_ConcatenatesOntoExistingValue()
    {
        var result = Run("DECLARE @x NVARCHAR(50) = 'a'; SET @x += 'b';");

        Assert.Equal("ab", FlattenLitText(result["@x"]));
    }

    [Fact]
    public void Set_AddEquals_OnUninitializedDeclareHole_AppendsRatherThanTainting()
    {

        var result = Run("DECLARE @x NVARCHAR(50); SET @x += 'b';");

        var template = Assert.IsType<SqlTextValue.Template>(result["@x"]);
        Assert.Equal(2, template.Pieces.Count);
        Assert.Equal(HoleKind.UninitializedDeclare, Assert.IsType<TemplatePiece.Hole>(template.Pieces[0]).Kind);
        Assert.Equal("b", Assert.IsType<TemplatePiece.Lit>(template.Pieces[1]).Text);
    }

    [Fact]
    public void Set_UnsupportedAssignmentKind_HavocsToTypedHoleWhenDeclaredTypeKnown()
    {
        var result = Run("DECLARE @x INT = 5; SET @x -= 1;");

        var template = Assert.IsType<SqlTextValue.Template>(result["@x"]);
        var hole = Assert.IsType<TemplatePiece.Hole>(Assert.Single(template.Pieces));
        Assert.Equal(HoleKind.HavocWrite, hole.Kind);
        Assert.Equal(new SqlType(SqlTypeCategory.Int), hole.Type);
    }

    [Fact]
    public void Set_UnsupportedAssignmentKind_WithNoDeclaredType_Taints()
    {
        var result = Run("SET @x -= 1;");

        Assert.Equal("unsupported-assignment", TaintReason(result["@x"]));
    }

    [Fact]
    public void SelectAssignment_PureShape_Folds()
    {
        var result = Run("DECLARE @x NVARCHAR(50); SELECT @x = 'literal';");

        Assert.Equal("literal", LitText(result["@x"]));
    }

    [Fact]
    public void SelectAssignment_WithFromClause_HavocsToTypedHoleWhenDeclaredTypeKnown()
    {
        var result = Run("DECLARE @x NVARCHAR(50); SELECT @x = name FROM sys.tables;");

        var template = Assert.IsType<SqlTextValue.Template>(result["@x"]);
        var hole = Assert.IsType<TemplatePiece.Hole>(Assert.Single(template.Pieces));
        Assert.Equal(HoleKind.HavocWrite, hole.Kind);
        Assert.Equal(new SqlType(SqlTypeCategory.NVarChar, Length: 50), hole.Type);
    }

    [Fact]
    public void SelectAssignment_WithFromClause_WithNoDeclaredType_Taints()
    {
        var result = Run("SELECT @x = name FROM sys.tables;");

        Assert.Equal("select-assignment-not-pure", TaintReason(result["@x"]));
    }

    [Fact]
    public void SelectAssignment_WithFromClause_SelfAddWhereVariableIsNotLeftmostOperand_IsNotRecognizedAsSelfReferentialAppend()
    {
        var result = Run("DECLARE @x NVARCHAR(50) = 'a'; SELECT @x = 'literal' + @x FROM sys.tables;");

        var template = Assert.IsType<SqlTextValue.Template>(result["@x"]);
        var hole = Assert.IsType<TemplatePiece.Hole>(Assert.Single(template.Pieces));
        Assert.Equal(HoleKind.HavocWrite, hole.Kind);
    }

    [Fact]
    public void FetchIntoVariable_UnmodeledStatement_HavocsToTypedHoleWhenDeclaredTypeKnown()
    {
        var result = Run(
            "DECLARE @x NVARCHAR(50) = 'before'; " +
            "DECLARE cur CURSOR FOR SELECT name FROM sys.tables; " +
            "FETCH NEXT FROM cur INTO @x;");

        var template = Assert.IsType<SqlTextValue.Template>(result["@x"]);
        var hole = Assert.IsType<TemplatePiece.Hole>(Assert.Single(template.Pieces));
        Assert.Equal(HoleKind.HavocWrite, hole.Kind);
        Assert.Equal(new SqlType(SqlTypeCategory.NVarChar, Length: 50), hole.Type);
    }

    [Fact]
    public void PrintStatement_WritesNoVariables_LeavesStateUntouched()
    {
        var result = Run("DECLARE @x NVARCHAR(50) = 'unchanged'; PRINT 'hello';");

        Assert.Equal("unchanged", LitText(result["@x"]));
    }

    [Fact]
    public void Exec_LiteralString_EmitsOneHighConfidenceScript()
    {
        Run("EXEC('SELECT * FROM Users');", out var findings, out var scripts);

        var script = Assert.Single(scripts);
        Assert.Equal("SELECT * FROM Users", script.InnerText);
        Assert.Equal(FindingConfidence.High, script.Confidence);
        Assert.Empty(findings);
    }

    [Fact]
    public void Exec_ConcatenatedLiteralAndVariable_FoldsIntoOneScript()
    {
        Run("DECLARE @tbl NVARCHAR(50) = 'Users'; EXEC('SELECT * FROM ' + @tbl);", out var findings, out var scripts);

        var script = Assert.Single(scripts);
        Assert.Equal("SELECT * FROM Users", script.InnerText);
        Assert.Empty(findings);
    }

    [Fact]
    public void Exec_UnresolvedVariable_EmitsUnanalyzableFinding()
    {
        Run("EXEC(@sql);", out var findings, out var scripts);

        Assert.Empty(scripts);
        var finding = Assert.Single(findings);
        Assert.Equal(DynamicSqlOutcome.Unanalyzable, finding.Outcome);
        Assert.Equal("variable-not-in-scope", finding.Reason);
    }

    [Fact]
    public void Exec_BranchDivergentAssembly_EmitsOneScriptPerAlternative()
    {
        Run(
            "DECLARE @sql NVARCHAR(MAX) = 'SELECT 1'; " +
            "IF 1 = 1 SET @sql = 'SELECT 2'; " +
            "EXEC(@sql);",
            out var findings, out var scripts);

        Assert.Empty(findings);
        var texts = scripts.Select(s => s.InnerText).OrderBy(t => t, StringComparer.Ordinal).ToList();
        Assert.Equal(["SELECT 1", "SELECT 2"], texts);
    }

    [Fact]
    public void Exec_HoleInAssembly_EmitsMediumConfidenceScriptWithPlaceholder()
    {
        Run("DECLARE @sql NVARCHAR(MAX); EXEC(@sql);", out var findings, out var scripts);

        Assert.Empty(findings);
        var script = Assert.Single(scripts);
        Assert.Equal(FindingConfidence.Medium, script.Confidence);
        Assert.NotNull(script.PlaceholderOccurrences);
        Assert.Single(script.PlaceholderOccurrences!);
    }

    [Fact]
    public void SpExecuteSql_PositionalStatementArgument_EmitsScript()
    {
        Run("EXEC sp_executesql N'SELECT * FROM Users';", out var findings, out var scripts);

        var script = Assert.Single(scripts);
        Assert.Equal("SELECT * FROM Users", script.InnerText);
        Assert.Empty(findings);
    }

    [Fact]
    public void SpExecuteSql_WithParameterDeclarationText_CapturesItVerbatim()
    {
        Run(
            "EXEC sp_executesql N'SELECT * FROM Users WHERE Id = @Id', N'@Id INT', @Id = 5;",
            out var findings, out var scripts);

        var script = Assert.Single(scripts);
        Assert.Equal("@Id INT", script.ParameterDeclarationText);
        Assert.Empty(findings);
    }

    [Fact]
    public void SpExecuteSql_NamedArgumentsOutOfPositionalOrder_StillResolvesStatementAndParamsByName()
    {
        Run(
            "EXEC sp_executesql @params = N'@Id INT', @stmt = N'SELECT * FROM Users WHERE Id = @Id';",
            out var findings, out var scripts);

        var script = Assert.Single(scripts);
        Assert.Equal("SELECT * FROM Users WHERE Id = @Id", script.InnerText);
        Assert.Equal("@Id INT", script.ParameterDeclarationText);
        Assert.Empty(findings);
    }

    [Fact]
    public void FetchCursorStatement_WithoutIntoClause_HavocsNoVariables()
    {
        var result = Run(
            "DECLARE @x NVARCHAR(50) = 'unchanged'; " +
            "DECLARE cur CURSOR FOR SELECT name FROM sys.tables; " +
            "FETCH NEXT FROM cur;");

        Assert.Equal("unchanged", LitText(result["@x"]));
    }

    [Fact]
    public void SpExecuteSql_NoArguments_EmitsUnanalyzableFinding()
    {
        Run("EXEC sp_executesql;", out var findings, out var scripts);

        Assert.Empty(scripts);
        Assert.Equal("non-literal-argument", Assert.Single(findings).Reason);
    }

    [Fact]
    public void OrdinaryProcedureCall_HavocsReferencedTrackedVariablesToTypedHoleWhenDeclaredTypeKnown()
    {
        var result = Run(
            "DECLARE @rc INT = 1; DECLARE @unrelated NVARCHAR(50) = 'kept'; " +
            "EXEC @rc = dbo.SomeProc @rc OUTPUT;",
            out var findings, out var scripts);

        Assert.Empty(scripts);
        Assert.Empty(findings);
        var template = Assert.IsType<SqlTextValue.Template>(result["@rc"]);
        var hole = Assert.IsType<TemplatePiece.Hole>(Assert.Single(template.Pieces));
        Assert.Equal(HoleKind.HavocWrite, hole.Kind);
        Assert.Equal(new SqlType(SqlTypeCategory.Int), hole.Type);
        Assert.Equal("kept", LitText(result["@unrelated"]));
    }

    [Fact]
    public void SpExecuteSql_WithOutputArgument_HavocsCallerVariable()
    {
        var result = Run(
            "DECLARE @v NVARCHAR(50) = 'before'; " +
            "EXEC sp_executesql N'SELECT 1', N'@out nvarchar(50) OUTPUT', @out = @v OUTPUT;",
            out _, out var scripts);

        Assert.NotEmpty(scripts);
        var template = Assert.IsType<SqlTextValue.Template>(result["@v"]);
        var hole = Assert.IsType<TemplatePiece.Hole>(Assert.Single(template.Pieces));
        Assert.Equal(HoleKind.HavocWrite, hole.Kind);
        Assert.Equal(new SqlType(SqlTypeCategory.NVarChar, Length: 50), hole.Type);
    }

    [Fact]
    public void SpExecuteSql_ParamsArgumentIsUnresolvedVariable_OmitsParameterDeclarationTextButStillEmitsStatement()
    {
        Run("EXEC sp_executesql N'SELECT 1', @paramsVar;", out var findings, out var scripts);

        var script = Assert.Single(scripts);
        Assert.Equal("SELECT 1", script.InnerText);
        Assert.Null(script.ParameterDeclarationText);
        Assert.Empty(findings);
    }

    [Fact]
    public void SpExecuteSql_ParamsArgumentIsUninitializedVariable_ContainsHoleSoOmitsParameterDeclarationText()
    {
        Run(
            "DECLARE @paramsVar NVARCHAR(200); EXEC sp_executesql N'SELECT 1', @paramsVar;",
            out var findings, out var scripts);

        var script = Assert.Single(scripts);
        Assert.Equal("SELECT 1", script.InnerText);
        Assert.Null(script.ParameterDeclarationText);
        Assert.Empty(findings);
    }

    [Fact]
    public void CursorDefinitionContainingSelectAssignment_TreatedAsUnsupportedStatement_HavocsAssignedVariable()
    {
        var result = Run(
            "DECLARE @x NVARCHAR(50) = 'before'; DECLARE cur CURSOR FOR SELECT @x = 'ignored';");

        var template = Assert.IsType<SqlTextValue.Template>(result["@x"]);
        var hole = Assert.IsType<TemplatePiece.Hole>(Assert.Single(template.Pieces));
        Assert.Equal(HoleKind.HavocWrite, hole.Kind);
        Assert.Equal(new SqlType(SqlTypeCategory.NVarChar, Length: 50), hole.Type);
    }

    [Theory]
    [InlineData("DECLARE @s NVARCHAR(50) = QUOTENAME('a', '[]');", "[a]")]
    [InlineData("DECLARE @s NVARCHAR(50) = QUOTENAME('a', '`');", "`a`")]
    [InlineData("DECLARE @s NVARCHAR(50) = SUBSTRING('abc', 0, 2);", "a")]
    [InlineData("DECLARE @s NVARCHAR(50) = REPLACE('abc', '', 'x');", "abc")]
    [InlineData("DECLARE @s NVARCHAR(50) = STUFF('abc', 2, 1, NULL);", "ac")]
    [InlineData("DECLARE @s NVARCHAR(50) = CONCAT('SELECT ', 1, NULL);", "SELECT 1")]
    [InlineData("DECLARE @s NVARCHAR(50) = UNISTR(N'\\0041\\+01F600');", "A\U0001F600")]
    [InlineData("DECLARE @s NVARCHAR(50) = UNISTR(N'#0041#+01F600', '#');", "A\U0001F600")]
    public void BuiltinFolding_MatchesSqlServerSemantics(string sql, string expected)
    {
        var result = Run(sql);

        Assert.Equal(expected, FlattenLitText(result["@s"]));
    }

    [Fact]
    public void SpExecuteSql_PositionalArgumentBinding_MapsToDeclaredFormalParameter()
    {
        Run(
            "DECLARE @v INT = 42; EXEC sp_executesql N'SELECT @p', N'@p INT', @v;",
            out _, out var scripts);

        var script = Assert.Single(scripts);
        Assert.NotNull(script.ArgumentBindings);
        Assert.Equal("@v", script.ArgumentBindings["@p"]);
    }

    [Theory]
    [InlineData("EXEC sp_executesql 'SELECT 1';")]
    [InlineData("DECLARE @s VARCHAR(50) = 'SELECT 1'; EXEC sp_executesql @s;")]
    [InlineData("EXEC sp_executesql N'SELECT 1', '@x INT';")]
    public void SpExecuteSql_NonUnicodeStatementOrParams_ReportsUnanalyzable(string sql)
    {
        Run(sql, out var findings, out var scripts);

        Assert.Empty(scripts);
        var finding = Assert.Single(findings);
        Assert.Equal("sp-executesql-non-unicode-argument", finding.Reason);
    }
}
