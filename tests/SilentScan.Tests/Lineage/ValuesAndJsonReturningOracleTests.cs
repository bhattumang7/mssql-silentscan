using SilentScan.Core.Catalog;
using SilentScan.Core.Lineage;
using SilentScan.Core.Parsing;
using SilentScan.Core.Predicates;
using SilentScan.Core.Rules;
using SilentScan.Core.TypeInference;
using SilentScan.Tests.Support;
using SilentScan.Verify;

namespace SilentScan.Tests.Lineage;

[Trait("Category", "Oracle")]
public sealed class ValuesAndJsonReturningOracleTests : OracleTestFixture
{
    protected override SqlServerOptions Options => SqlServerOptions.LocalDockerLatest;
    private const string SchemaSql = """
        CREATE TABLE dbo.Targets
        (
            Code VARCHAR(20) NOT NULL,
            Val INT NOT NULL,
            INDEX IX_Code (Code)
        );
        GO
        CREATE VIEW dbo.vw_ValuesAndJson AS
        SELECT
            JSON_VALUE(CAST('{"a":1}' AS json), '$.a' RETURNING INT) AS JvInt,
            JSON_VALUE(CAST('{"a":"hi"}' AS json), '$.a' RETURNING VARCHAR(10)) AS JvVc,
            vs.x AS StrVal,
            vn.n AS NumVal
        FROM (VALUES ('a'), ('abc')) AS vs(x)
        CROSS JOIN (VALUES (1), (1.5)) AS vn(n);
        GO
        SELECT 1 FROM dbo.vw_ValuesAndJson WHERE StrVal = N'abc';
        SELECT 1 FROM dbo.Targets t JOIN dbo.vw_ValuesAndJson v ON t.Code = v.StrVal;
        SELECT 1 FROM dbo.Targets t JOIN dbo.vw_ValuesAndJson v ON t.Code = v.JvVc;
        """;

    protected override string Ddl => SchemaSql;

    [Fact]
    public async Task StaticPipelineAndLiveSqlServerAgreeOnJsonReturningAndValuesBranchTypes()
    {
        var parseResult = SqlScriptParser.ParseText("values_json.sql", SchemaSql);
        Assert.False(parseResult.HasErrors);
        var catalog = CatalogBuilder.Build([parseResult], manifestDeclaredCollation: "SQL_Latin1_General_CP1_CI_AS");
        var lineage = LineageResolver.Resolve(catalog, [parseResult]);
        var extracted = TypedPredicateExtractor.Extract(parseResult, catalog, lineage);

        var view = lineage.Find("dbo.vw_ValuesAndJson")!;
        Assert.Equal(SqlTypeCategory.Int, ColumnProvenanceAnalysis.TryGetScalarType(view.FindColumn("JvInt")!.Provenance)?.Category);
        Assert.Equal(SqlTypeCategory.VarChar, ColumnProvenanceAnalysis.TryGetScalarType(view.FindColumn("JvVc")!.Provenance)?.Category);
        var strType = ColumnProvenanceAnalysis.TryGetScalarType(view.FindColumn("StrVal")!.Provenance);
        Assert.NotNull(strType);
        Assert.Equal(SqlTypeCategory.VarChar, strType!.Category);
        Assert.Equal(3, strType.Length);

        Assert.Single(extracted.TypedFindings, f => f.Column.ColumnName == "StrVal" && f.Verdict == Verdict.ScanForced);
        Assert.Equal(2, extracted.TypedFindings.Count(f => f.Column.ColumnName == "Code" && f.Verdict == Verdict.SeekPreserved));
        Assert.DoesNotContain(extracted.TypedFindings, f => f.Column.ColumnName == "Code" && f.Verdict == Verdict.ScanForced);

        await using var conn = await OpenConnectionAsync();
        await ExecuteAsync(conn, """
            SELECT TOP 0
                JSON_VALUE(CAST('{"a":1}' AS json), '$.a' RETURNING INT) AS JvInt,
                JSON_VALUE(CAST('{"a":"hi"}' AS json), '$.a' RETURNING VARCHAR(10)) AS JvVc,
                vs.x AS StrVal,
                vn.n AS NumVal
            INTO #Obs
            FROM (VALUES ('a'), ('abc')) AS vs(x)
            CROSS JOIN (VALUES (1), (1.5)) AS vn(n);
            """);
        var actualJvVc = await ScalarAsync<string>(conn, "SELECT t.name + '(' + CAST(c.max_length AS varchar(10)) + ')' FROM tempdb.sys.columns c JOIN tempdb.sys.types t ON c.user_type_id = t.user_type_id WHERE c.object_id = OBJECT_ID('tempdb..#Obs') AND c.name = 'JvVc';");
        var actualStrVal = await ScalarAsync<string>(conn, "SELECT t.name + '(' + CAST(c.max_length AS varchar(10)) + ')' FROM tempdb.sys.columns c JOIN tempdb.sys.types t ON c.user_type_id = t.user_type_id WHERE c.object_id = OBJECT_ID('tempdb..#Obs') AND c.name = 'StrVal';");
        var actualNumVal = await ScalarAsync<string>(conn, "SELECT t.name + '(' + CAST(c.precision AS varchar(10)) + ',' + CAST(c.scale AS varchar(10)) + ')' FROM tempdb.sys.columns c JOIN tempdb.sys.types t ON c.user_type_id = t.user_type_id WHERE c.object_id = OBJECT_ID('tempdb..#Obs') AND c.name = 'NumVal';");

        Assert.Equal("varchar(10)", actualJvVc);
        Assert.Equal("varchar(3)", actualStrVal);
        Assert.Equal("numeric(2,1)", actualNumVal);

        var capture = new SilentScan.Verify.Oracle.PlanXmlCapture(Options);
        var scanForcedPlan = await capture.CaptureAsync(DatabaseName, "SELECT 1 FROM dbo.Targets t JOIN dbo.vw_ValuesAndJson v ON t.Code = v.StrVal;");
        var conversions = SilentScan.Verify.Oracle.ConvertImplicitDetector.FindColumnConversions(scanForcedPlan);
        Assert.DoesNotContain(conversions, c => string.Equals(c.Column, "Code", StringComparison.OrdinalIgnoreCase));
    }
}
