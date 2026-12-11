using SilentScan.Core.Catalog;
using SilentScan.Core.Parsing;
using SilentScan.Core.Reporting;
using SilentScan.Core.Rules;
using SilentScan.Tests.Support;
using SilentScan.Core.TypeInference;
using SilentScan.Core.Predicates;

namespace SilentScan.Tests.Predicates;

[Trait("Category", "Oracle")]
public sealed class ComputedColumnPipelineTests : OracleTestFixture
{
    private const string ConcatSql = """
        CREATE TABLE dbo.People (
            FirstName varchar(40) NOT NULL,
            LastName varchar(40) NOT NULL,
            FullName AS (FirstName + ' ' + LastName));
        GO
        SELECT 1 FROM dbo.People WHERE FullName = N'John Smith';
        """;

    private const string BuiltinFunctionSql = """
        CREATE TABLE dbo.Events (
            OccurredAt datetime NOT NULL,
            OccurredYear AS (YEAR(OccurredAt)));
        GO
        SELECT 1 FROM dbo.Events WHERE OccurredYear = 2024;
        """;

    private const string IsNullParitySql = """
        CREATE TABLE dbo.Accounts (
            Code varchar(50) NOT NULL,
            NullableCode nvarchar(50) NULL,
            INDEX IX_Code (Code));
        GO
        CREATE VIEW dbo.vw_Accounts AS SELECT ISNULL(NullableCode, N'x') AS SafeCode FROM dbo.Accounts;
        GO
        SELECT 1 FROM dbo.Accounts WHERE Code = ISNULL(NullableCode, N'x');
        """;

    private const string UdfComputedSql = """
        CREATE FUNCTION dbo.fn_GetComputedCode(@id int)
        RETURNS varchar(10)
        AS
        BEGIN
            RETURN CAST(@id AS varchar(10));
        END;
        GO
        CREATE TABLE dbo.UdfComputed (
            Id int NOT NULL,
            Code AS (dbo.fn_GetComputedCode(Id)));
        GO
        SELECT 1 FROM dbo.UdfComputed WHERE Code = N'abc';
        SELECT 1 FROM dbo.UdfComputed WHERE Code = 'abc';
        """;

    protected override string Ddl => ConcatSql + "\nGO\n" + BuiltinFunctionSql + "\nGO\n" + IsNullParitySql + "\nGO\n" + UdfComputedSql;

    [Fact]
    public async Task StringConcatenationComputedColumn_AgainstNvarcharLiteral_ClassifiesScanForced_OracleConfirmed()
    {
        var report = await EngineAuthoritativeScan.ScanAsync(ConcatSql, "SQL_Latin1_General_CP1_CI_AS");

        var finding = Assert.Single(report.Find<TypedPredicateFinding>("TypedPredicateExtractor"), f => f.Column.ColumnName == "FullName");
        Assert.Equal(Verdict.ScanForced, finding.Verdict);

        var probe = "SELECT 1 FROM dbo.People WHERE FullName = N'John Smith';";
        var planXml = await new SilentScan.Verify.Oracle.PlanXmlCapture(Options).CaptureAsync(DatabaseName, probe);
        var conversions = SilentScan.Verify.Oracle.ConvertImplicitDetector.FindColumnConversions(planXml);
        Assert.Contains(conversions, c =>
            string.Equals(c.Table, "People", StringComparison.OrdinalIgnoreCase)
            && (string.Equals(c.Column, "FirstName", StringComparison.OrdinalIgnoreCase)
                || string.Equals(c.Column, "LastName", StringComparison.OrdinalIgnoreCase)));
    }

    [Fact]
    public async Task ComputedColumnBuiltInFunctionExpression_ClassifiesInsteadOfStayingUnknown()
    {

        var report = await EngineAuthoritativeScan.ScanAsync(BuiltinFunctionSql, "SQL_Latin1_General_CP1_CI_AS");

        Assert.Empty(report.Find<TypedPredicateFinding>("TypedPredicateExtractor"));
        Assert.Equal(1, report.TypedPredicateSummary.SeekPreservedCount);
    }

    [Fact]
    public async Task IsNullExpression_TypesIdenticallyWhetherAsPredicateOperandOrViewColumn_OracleConfirmed()
    {

        var report = await EngineAuthoritativeScan.ScanAsync(IsNullParitySql, "SQL_Latin1_General_CP1_CI_AS");

        var finding = Assert.Single(report.Find<TypedPredicateFinding>("TypedPredicateExtractor"), f => f.Column.ColumnName == "Code");
        Assert.Equal(Verdict.ScanForced, finding.Verdict);

        var parseResult = SqlScriptParser.ParseText("isnull_parity.sql", IsNullParitySql);
        var catalog = CatalogBuilder.Build([parseResult]);
        var lineage = Core.Lineage.LineageResolver.Resolve(catalog, [parseResult]);
        var view = lineage.Find("dbo.vw_Accounts")!;
        var expr = Assert.IsType<Core.Lineage.ColumnProvenance.Expression>(view.FindColumn("SafeCode")!.Provenance);

        Assert.NotNull(expr.InferredType);
        Assert.Equal(SqlTypeCategory.NVarChar, expr.InferredType!.Category);

        var results = await PipelineOracleVerification.VerifyAsync(Options, DatabaseName, [finding]);
        PipelineOracleVerification.AssertAllConfirmed(results);
    }

    [Fact]
    public async Task UdfComputedColumn_AgainstNvarcharLiteral_ClassifiesScanForced_OracleConfirmed()
    {
        var parseResult = SqlScriptParser.ParseText("udf_computed.sql", UdfComputedSql);
        Assert.False(parseResult.HasErrors);
        var catalog = CatalogBuilder.Build([parseResult], manifestDeclaredCollation: "SQL_Latin1_General_CP1_CI_AS");
        var lineage = Core.Lineage.LineageResolver.Resolve(catalog, [parseResult]);
        var extracted = TypedPredicateExtractor.Extract(parseResult, catalog, lineage);

        var fileFinding = Assert.Single(extracted.TypedFindings, f => f.Column.ColumnName == "Code" && f.Verdict == Verdict.ScanForced);
        Assert.Equal(SqlTypeCategory.VarChar, fileFinding.Column.Type!.Category);
        Assert.Equal(10, fileFinding.Column.Type.Length);
        var fileControl = Assert.Single(extracted.TypedFindings, f => f.Column.ColumnName == "Code" && f.Verdict == Verdict.SeekPreserved);
        Assert.Equal(fileFinding.Line + 1, fileControl.Line);

        var report = await EngineAuthoritativeScan.ScanAsync(UdfComputedSql, "SQL_Latin1_General_CP1_CI_AS");
        var liveFinding = Assert.Single(report.Find<TypedPredicateFinding>("TypedPredicateExtractor"), f => f.Column.ColumnName == "Code");
        Assert.Equal(Verdict.ScanForced, liveFinding.Verdict);
        Assert.Equal(1, report.TypedPredicateSummary.SeekPreservedCount);

        var capture = new SilentScan.Verify.Oracle.PlanXmlCapture(Options);
        var planMismatch = await capture.CaptureAsync(DatabaseName, "SELECT 1 FROM dbo.UdfComputed WHERE Code = N'abc';");
        var conversionsMismatch = SilentScan.Verify.Oracle.ConvertImplicitDetector.FindColumnConversions(planMismatch);
        Assert.Contains(conversionsMismatch, c =>
            string.Equals(c.Table, "UdfComputed", StringComparison.OrdinalIgnoreCase)
            && string.Equals(c.Column, "Code", StringComparison.OrdinalIgnoreCase));

        var planMatch = await capture.CaptureAsync(DatabaseName, "SELECT 1 FROM dbo.UdfComputed WHERE Code = 'abc';");
        var conversionsMatch = SilentScan.Verify.Oracle.ConvertImplicitDetector.FindColumnConversions(planMatch);
        Assert.DoesNotContain(conversionsMatch, c =>
            string.Equals(c.Table, "UdfComputed", StringComparison.OrdinalIgnoreCase)
            && string.Equals(c.Column, "Code", StringComparison.OrdinalIgnoreCase));
    }
}
