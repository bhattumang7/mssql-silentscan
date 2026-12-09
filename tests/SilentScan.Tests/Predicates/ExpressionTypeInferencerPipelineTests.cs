using SilentScan.Core.Catalog;
using SilentScan.Core.Lineage;
using SilentScan.Core.Parsing;
using SilentScan.Core.Predicates;
using SilentScan.Core.Reporting;
using SilentScan.Core.Rules;
using SilentScan.Tests.Support;

namespace SilentScan.Tests.Predicates;

[Trait("Category", "Oracle")]
public sealed class ExpressionTypeInferencerPipelineTests : OracleTestFixture
{
    private const string CoalesceSql = """
        CREATE TABLE dbo.Accounts (Code varchar(20) COLLATE SQL_Latin1_General_CP1_CI_AS NOT NULL, INDEX IX_Code (Code));
        GO
        CREATE PROCEDURE dbo.usp_FindAccount @VarcharParam varchar(20), @NVarcharParam nvarchar(20) AS
            SELECT Code FROM dbo.Accounts WHERE Code = COALESCE(@VarcharParam, @NVarcharParam);
        """;

    protected override string Ddl => CoalesceSql;

    [Fact]
    public async Task VarcharColumnAgainstCoalesceOfVarcharAndNvarcharParams_ClassifiesScanForced_OracleConfirmed()
    {

        var report = await EngineAuthoritativeScan.ScanAsync(CoalesceSql, "SQL_Latin1_General_CP1_CI_AS");

        var finding = Assert.Single(report.Find<TypedPredicateFinding>("TypedPredicateExtractor"), f => f.Column.ColumnName == "Code");
        Assert.Equal(Verdict.ScanForced, finding.Verdict);
        Assert.True(finding.Column.Indexed);

        var results = await PipelineOracleVerification.VerifyAsync(Options, DatabaseName, [finding]);
        PipelineOracleVerification.AssertAllConfirmed(results);
    }

    [Fact]
    public void NullIf_DoesNotMergeByPrecedence_ClassifiesUsingFirstExpressionTypeOnly()
    {

        var sql = """
            CREATE TABLE dbo.AccountsNullIf (Code varchar(20) COLLATE SQL_Latin1_General_CP1_CI_AS NOT NULL, INDEX IX_Code (Code));
            GO
            CREATE PROCEDURE dbo.usp_FindAccountNullIf @VarcharParam varchar(20), @NVarcharParam nvarchar(20) AS
                SELECT Code FROM dbo.AccountsNullIf WHERE Code = NULLIF(@VarcharParam, @NVarcharParam);
            """;

        var parseResult = SqlScriptParser.ParseText("nullif.sql", sql);
        var catalog = CatalogBuilder.Build([parseResult]);
        var lineage = LineageResolver.Resolve(catalog, [parseResult]);
        var result = TypedPredicateExtractor.Extract(parseResult, catalog, lineage);

        var finding = Assert.Single(result.TypedFindings, f => f.Column.ColumnName == "Code");
        Assert.Equal(Verdict.SeekPreserved, finding.Verdict);
    }

    [Fact]
    public async Task CastToVarchar_PropagatesSourceCollationInPipeline_OracleConfirmed()
    {
        var sql = """
            CREATE TABLE dbo.AccountsCast (
                Id INT IDENTITY PRIMARY KEY,
                Code VARCHAR(20) COLLATE Latin1_General_100_CS_AS NOT NULL,
                Other VARCHAR(20) COLLATE Latin1_General_100_CI_AS NOT NULL,
                INDEX IX_Other (Other)
            );
            GO
            CREATE PROCEDURE dbo.usp_MatchCast @Code VARCHAR(20) AS
                SELECT Id FROM dbo.AccountsCast WHERE Other = CAST(@Code AS VARCHAR(50));
            """;

        var parseResult = SqlScriptParser.ParseText("cast.sql", sql);
        var catalog = CatalogBuilder.Build([parseResult], manifestDeclaredCollation: "Latin1_General_100_CI_AS");
        var lineage = LineageResolver.Resolve(catalog, [parseResult]);
        var extracted = TypedPredicateExtractor.Extract(parseResult, catalog, lineage);
        var finding = Assert.Single(extracted.TypedFindings, f => f.Column.ColumnName == "Other");
        Assert.Equal(Verdict.SeekPreserved, finding.Verdict);

        var colSql = """
            CREATE TABLE dbo.AccountsCastCol (
                Id INT IDENTITY PRIMARY KEY,
                Code VARCHAR(20) COLLATE Latin1_General_100_CS_AS NOT NULL,
                Other VARCHAR(20) COLLATE Latin1_General_100_CI_AS NOT NULL,
                INDEX IX_Other (Other)
            );
            GO
            CREATE PROCEDURE dbo.usp_MatchCastCol AS
                SELECT Id FROM dbo.AccountsCastCol WHERE Other = CAST(Code AS VARCHAR(50));
            """;

        var colParse = SqlScriptParser.ParseText("castcol.sql", colSql);
        var colCatalog = CatalogBuilder.Build([colParse], manifestDeclaredCollation: "Latin1_General_100_CI_AS");
        var colLineage = LineageResolver.Resolve(colCatalog, [colParse]);
        var colExtracted = TypedPredicateExtractor.Extract(colParse, colCatalog, colLineage);
        var colFinding = Assert.Single(colExtracted.TypedFindings, f => f.Column.ColumnName == "Other");
        Assert.Equal(Verdict.OperandClash, colFinding.Verdict);

        await using var connection = new Microsoft.Data.SqlClient.SqlConnection(Options.BuildConnectionString(DatabaseName));
        await connection.OpenAsync();
        await using var cmd = new Microsoft.Data.SqlClient.SqlCommand(
            "SELECT system_type_name, collation_name FROM sys.dm_exec_describe_first_result_set(N'SELECT CAST(Code AS VARCHAR(50)) FROM dbo.AccountsCastCol;', NULL, 0);",
            connection);
        await using var prep = new Microsoft.Data.SqlClient.SqlCommand(
            "IF OBJECT_ID('dbo.AccountsCastCol') IS NULL CREATE TABLE dbo.AccountsCastCol (Code VARCHAR(20) COLLATE Latin1_General_100_CS_AS NOT NULL);",
            connection);
        await prep.ExecuteNonQueryAsync();
        await using var reader = await cmd.ExecuteReaderAsync();
        Assert.True(await reader.ReadAsync());
        Assert.Equal("varchar(50)", reader.GetString(0));
        Assert.Equal("Latin1_General_100_CS_AS", reader.GetString(1));
    }
}
