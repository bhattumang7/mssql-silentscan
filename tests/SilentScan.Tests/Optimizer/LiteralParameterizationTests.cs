using Microsoft.SqlServer.TransactSql.ScriptDom;
using SilentScan.Core.Catalog;
using SilentScan.Core.Optimizer.Algebrizer;
using SilentScan.Core.Optimizer.Ir;
using SilentScan.Core.Parsing;
using SilentScan.Core.TypeInference;

namespace SilentScan.Tests.Optimizer;

public sealed class LiteralParameterizationTests
{
    [Theory]
    [InlineData(0L, true, SqlTypeCategory.TinyInt)]
    [InlineData(255L, true, SqlTypeCategory.TinyInt)]
    [InlineData(256L, true, SqlTypeCategory.SmallInt)]
    [InlineData(32767L, true, SqlTypeCategory.SmallInt)]
    [InlineData(32768L, true, SqlTypeCategory.Int)]
    [InlineData(-1L, true, SqlTypeCategory.SmallInt)]
    [InlineData(-32768L, true, SqlTypeCategory.SmallInt)]
    [InlineData(-32769L, true, SqlTypeCategory.Int)]
    [InlineData(1L, false, SqlTypeCategory.Int)]
    public void IntegerParameterTakesTheNarrowestTypeInAComparison(long value, bool comparisonOperand, SqlTypeCategory expected)
    {
        var literal = new ScaConst(value, new SqlType(SqlTypeCategory.Int), false);

        Assert.Equal(expected, LiteralParameterizer.ParameterType(literal, comparisonOperand)!.Category);
    }

    [Theory]
    [InlineData(SqlTypeCategory.VarChar, SqlTypeCategory.VarChar, 8000)]
    [InlineData(SqlTypeCategory.Char, SqlTypeCategory.VarChar, 8000)]
    [InlineData(SqlTypeCategory.NVarChar, SqlTypeCategory.NVarChar, 4000)]
    [InlineData(SqlTypeCategory.NChar, SqlTypeCategory.NVarChar, 4000)]
    [InlineData(SqlTypeCategory.VarBinary, SqlTypeCategory.VarBinary, 8000)]
    public void StringAndBinaryParametersAreWidened(SqlTypeCategory category, SqlTypeCategory expected, int length)
    {
        var declared = LiteralParameterizer.ParameterType(new ScaConst("abc", new SqlType(category, 3), false), true)!;

        Assert.Equal((expected, length), (declared.Category, declared.Length!.Value));
    }

    [Theory]
    [InlineData("SELECT A FROM dbo.T WHERE A = 1", false)]
    [InlineData("SELECT T.A FROM dbo.T, dbo.U WHERE T.A = 1", true)]
    public void StatementReadingSeveralTablesInTheFromListKeepsItsLiterals(string query, bool kept)
    {
        var script = (TSqlScript)SqlScriptParser.ParseText("query.sql", query).Fragment!;
        var catalog = CatalogBuilder.Build([SqlScriptParser.ParseText("ddl.sql", "CREATE TABLE dbo.T (A INT NOT NULL);\nCREATE TABLE dbo.U (B INT NOT NULL);")]);

        var fate = PredicateLiteralParameterization.Decide(script.Batches[0].Statements[0], catalog, null);

        Assert.Equal(kept, fate == PredicateLiteralFate.Kept);
    }

    [Theory]
    [InlineData(1000, false)]
    [InlineData(1001, true)]
    public void StatementWithMoreThanAThousandParametersKeepsItsLiterals(int literals, bool kept)
    {
        var condition = string.Join(" AND ", Enumerable.Repeat("A = 1", literals));
        var script = (TSqlScript)SqlScriptParser.ParseText("query.sql", "SELECT A FROM dbo.T WHERE " + condition).Fragment!;
        var catalog = CatalogBuilder.Build([SqlScriptParser.ParseText("ddl.sql", "CREATE TABLE dbo.T (A INT NOT NULL);")]);

        var fate = PredicateLiteralParameterization.Decide(script.Batches[0].Statements[0], catalog, null);

        Assert.Equal(kept, fate == PredicateLiteralFate.Kept);
    }
}
