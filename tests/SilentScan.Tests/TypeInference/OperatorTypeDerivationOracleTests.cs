using Microsoft.Data.SqlClient;
using Microsoft.SqlServer.TransactSql.ScriptDom;
using SilentScan.Core.Parsing;
using SilentScan.Core.Rules;
using SilentScan.Core.TypeInference;
using SilentScan.Tests.Predicates;

namespace SilentScan.Tests.TypeInference;

public sealed class OperatorTypeDerivationFixture : ScannedDatabaseFixture
{
    protected override string Script => """
        CREATE TABLE dbo.OpProbe
        (
            Id INT NOT NULL PRIMARY KEY
        );
        GO
        """;
}

[Trait("Category", "Oracle")]
[Trait("Rule", FindingRuleIds.VerdictScanForcedRuleId)]
public sealed class OperatorTypeDerivationOracleTests(OperatorTypeDerivationFixture fixture) : IClassFixture<OperatorTypeDerivationFixture>
{
    private static ScalarExpression ParseSelectExpression(string sql)
    {
        var result = SqlScriptParser.ParseText("probe.sql", sql);
        Assert.Empty(result.Errors);
        var select = (SelectStatement)((TSqlScript)result.Fragment!).Batches[0].Statements[0];
        var spec = (QuerySpecification)select.QueryExpression;
        return ((SelectScalarExpression)spec.SelectElements[0]).Expression;
    }

    [Theory]
    [InlineData("DATE", SqlTypeCategory.Date, "INT", SqlTypeCategory.Int, "+")]
    [InlineData("DATETIME", SqlTypeCategory.DateTime, "INT", SqlTypeCategory.Int, "*")]
    [InlineData("BIT", SqlTypeCategory.Bit, "BIT", SqlTypeCategory.Bit, "+")]
    [InlineData("VARCHAR(10)", SqlTypeCategory.VarChar, "VARCHAR(10)", SqlTypeCategory.VarChar, "-")]
    [InlineData("FLOAT", SqlTypeCategory.Float, "INT", SqlTypeCategory.Int, "&")]
    public async Task InvalidBinaryArithmeticOrBitwise_FailsInSqlServerAndReturnsNullInTypeInferencer(
        string leftSql, SqlTypeCategory leftCat, string rightSql, SqlTypeCategory rightCat, string op)
    {
        var expr = ParseSelectExpression($"SELECT @l {op} @r;");
        var inferred = ExpressionTypeInferencer.Resolve(
            expr,
            e => e is VariableReference v
                ? v.Name == "@l"
                    ? new SqlType(leftCat, Length: leftCat == SqlTypeCategory.VarChar ? 10 : null)
                    : new SqlType(rightCat, Length: rightCat == SqlTypeCategory.VarChar ? 10 : null)
                : null,
            typeAliases: null);

        Assert.Null(inferred);

        var controlExpr = ParseSelectExpression("SELECT @l + @r;");
        var controlInferred = ExpressionTypeInferencer.Resolve(
            controlExpr,
            e => e is VariableReference v
                ? v.Name == "@l" ? new SqlType(SqlTypeCategory.DateTime) : new SqlType(SqlTypeCategory.Int)
                : null,
            typeAliases: null);
        Assert.Equal(SqlTypeCategory.DateTime, controlInferred?.Category);

        foreach (var server in fixture.Servers)
        {
            await using var connection = server.Connect();
            await connection.OpenAsync();

            var sql = $"DECLARE @l {leftSql}, @r {rightSql}; SELECT @l {op} @r;";
            await using var cmd = new SqlCommand(sql, connection);
            await Assert.ThrowsAsync<SqlException>(() => cmd.ExecuteScalarAsync());

            await using var controlCmd = new SqlCommand("DECLARE @l DATETIME = '20250101', @r INT = 1; SELECT @l + @r;", connection);
            var controlResult = await controlCmd.ExecuteScalarAsync();
            Assert.NotNull(controlResult);
        }
    }

    [Theory]
    [InlineData("FLOAT", SqlTypeCategory.Float)]
    [InlineData("DECIMAL(10,2)", SqlTypeCategory.Decimal)]
    [InlineData("VARCHAR(10)", SqlTypeCategory.VarChar)]
    public async Task InvalidBitwiseNot_FailsInSqlServerAndReturnsNullInTypeInferencer(string operandSql, SqlTypeCategory operandCat)
    {
        var expr = ParseSelectExpression("SELECT ~@x;");
        var inferred = ExpressionTypeInferencer.Resolve(
            expr,
            e => e is VariableReference ? new SqlType(operandCat, Length: operandCat == SqlTypeCategory.VarChar ? 10 : null, Precision: operandCat == SqlTypeCategory.Decimal ? 10 : null, Scale: operandCat == SqlTypeCategory.Decimal ? 2 : null) : null,
            typeAliases: null);

        Assert.Null(inferred);

        var controlExpr = ParseSelectExpression("SELECT ~@x;");
        var controlInferred = ExpressionTypeInferencer.Resolve(
            controlExpr,
            e => e is VariableReference ? new SqlType(SqlTypeCategory.Bit) : null,
            typeAliases: null);
        Assert.Equal(SqlTypeCategory.Bit, controlInferred?.Category);

        foreach (var server in fixture.Servers)
        {
            await using var connection = server.Connect();
            await connection.OpenAsync();

            var sql = $"DECLARE @x {operandSql}; SELECT ~@x;";
            await using var cmd = new SqlCommand(sql, connection);
            await Assert.ThrowsAsync<SqlException>(() => cmd.ExecuteScalarAsync());

            await using var controlCmd = new SqlCommand("DECLARE @x BIT = 1; SELECT ~@x;", connection);
            var controlResult = await controlCmd.ExecuteScalarAsync();
            Assert.False(Assert.IsType<bool>(controlResult));
        }
    }
}
