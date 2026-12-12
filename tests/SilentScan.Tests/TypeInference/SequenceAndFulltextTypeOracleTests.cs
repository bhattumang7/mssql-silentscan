using Microsoft.Data.SqlClient;
using Microsoft.SqlServer.TransactSql.ScriptDom;
using SilentScan.Core.Catalog;
using SilentScan.Core.Optimizer.Algebrizer;
using SilentScan.Core.Optimizer.Ir;
using SilentScan.Core.Parsing;
using SilentScan.Core.Rules;
using SilentScan.Core.TypeInference;
using SilentScan.Tests.Predicates;

namespace SilentScan.Tests.TypeInference;

public sealed class SequenceAndFulltextTypeFixture : ScannedDatabaseFixture
{
    private const string DdlScript = """
        CREATE SEQUENCE dbo.SeqTiny AS TINYINT START WITH 1 INCREMENT BY 1;
        GO
        CREATE SEQUENCE dbo.SeqDec AS DECIMAL(10, 0) START WITH 1 INCREMENT BY 1;
        GO
        CREATE TABLE dbo.FtProbe
        (
            Id INT NOT NULL PRIMARY KEY,
            Body NVARCHAR(100) NOT NULL
        );
        GO
        """;

    protected override string Script => DdlScript;

    internal static DatabaseCatalog BuildTestCatalog() => CatalogBuilder.Build([SqlScriptParser.ParseText("ddl.sql", DdlScript)]);
}

[Trait("Category", "Oracle")]
[Trait("Rule", FindingRuleIds.VerdictScanForcedRuleId)]
public sealed class SequenceAndFulltextTypeOracleTests(SequenceAndFulltextTypeFixture fixture) : IClassFixture<SequenceAndFulltextTypeFixture>
{
    [Theory]
    [InlineData("dbo.SeqTiny", SqlTypeCategory.TinyInt, "tinyint")]
    [InlineData("dbo.SeqDec", SqlTypeCategory.Decimal, "decimal(10,0)")]
    public async Task NextValueFor_DerivesSequenceDeclaredTypeInAlgebrizerAndOnSqlServer(
        string sequenceName, SqlTypeCategory expectedCategory, string expectedSqlTypeName)
    {
        var sql = $"SELECT NEXT VALUE FOR {sequenceName};";
        var parsed = SqlScriptParser.ParseText("seq.sql", sql);
        Assert.Empty(parsed.Errors);
        var select = (SelectStatement)((TSqlScript)parsed.Fragment!).Batches[0].Statements[0];
        var catalog = SequenceAndFulltextTypeFixture.BuildTestCatalog();

        var bound = SqlAlgebrizer.Bind(select, catalog);
        var proj = Assert.IsType<RelProject>(bound.Root);
        var exprType = ScalarTypeBinder.InferType(proj.Assignments[0].Expression, bound.ColRefs, catalog);
        Assert.NotNull(exprType);
        Assert.Equal(expectedCategory, exprType!.Category);

        foreach (var server in fixture.Servers)
        {
            await using var connection = server.Connect();
            await connection.OpenAsync();
            await using var cmd = new SqlCommand(
                "SELECT system_type_name FROM sys.dm_exec_describe_first_result_set(@sql, NULL, 0);",
                connection);
            cmd.Parameters.AddWithValue("@sql", sql);
            var actualTypeName = (string?)await cmd.ExecuteScalarAsync();
            Assert.Equal(expectedSqlTypeName, actualTypeName);
        }
    }

    [Fact]
    public void FullTextPredicate_DerivesBitTypeInAlgebrizer()
    {
        var sql = "SELECT Id FROM dbo.FtProbe WHERE CONTAINS(Body, 'hello');";
        var parsed = SqlScriptParser.ParseText("ft.sql", sql);
        Assert.Empty(parsed.Errors);
        var select = (SelectStatement)((TSqlScript)parsed.Fragment!).Batches[0].Statements[0];
        var catalog = SequenceAndFulltextTypeFixture.BuildTestCatalog();

        var bound = SqlAlgebrizer.Bind(select, catalog);
        var sel = Assert.IsType<RelSelect>(bound.Root is RelProject p ? p.Child : bound.Root);
        var binderType = ScalarTypeBinder.InferType(sel.Predicate, bound.ColRefs, catalog);
        Assert.Equal(SqlTypeCategory.Bit, binderType?.Category);
    }
}
