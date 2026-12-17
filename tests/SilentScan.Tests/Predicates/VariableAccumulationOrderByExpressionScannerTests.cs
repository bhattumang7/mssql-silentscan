using SilentScan.Core.Catalog;
using SilentScan.Core.Parsing;
using SilentScan.Core.Predicates;

namespace SilentScan.Tests.Predicates;

public sealed class VariableAccumulationOrderByExpressionScannerTests
{
    private const string Ddl = "CREATE TABLE dbo.T (K INT NOT NULL PRIMARY KEY, S VARCHAR(10) NOT NULL, N INT NOT NULL, M INT NOT NULL, D AS N + 1);"
        + "CREATE TABLE dbo.U (K INT NOT NULL PRIMARY KEY, S VARCHAR(10) NOT NULL, N INT NOT NULL, M INT NOT NULL);";

    private static IReadOnlyList<VariableAccumulationOrderByExpressionFinding> Scan(string sql)
    {
        var result = SqlScriptParser.ParseText("test.sql", $"{Ddl}\nGO\nDECLARE @r VARCHAR(100) = '';\n{sql}");
        Assert.False(result.HasErrors, string.Join("; ", result.Errors.Select(e => e.Message)));
        return VariableAccumulationOrderByExpressionScanner.Scan(result, CatalogBuilder.Build([result]));
    }

    [Theory]
    [InlineData("SELECT @r = @r + S FROM dbo.U ORDER BY UPPER(S);", "scalar-function")]
    [InlineData("SELECT @r = @r + S FROM dbo.U ORDER BY N / 2;", "division-or-modulo")]
    [InlineData("SELECT @r = @r + S FROM dbo.U ORDER BY N % 2;", "division-or-modulo")]
    [InlineData("SELECT @r = @r + S FROM dbo.U ORDER BY 1 - N;", "constant-minus-column")]
    [InlineData("SELECT @r = @r + S FROM dbo.U ORDER BY N + M;", "two-column-operands")]
    [InlineData("SELECT @r = @r + S FROM dbo.U ORDER BY S + S;", "string-concatenation")]
    [InlineData("SELECT @r = @r + S FROM dbo.U ORDER BY S + 'x';", "string-concatenation")]
    [InlineData("SELECT @r = @r + S FROM dbo.U ORDER BY N * -1;", "multiply-by-non-positive-constant")]
    [InlineData("SELECT @r = @r + S FROM dbo.U ORDER BY N * 0;", "multiply-by-non-positive-constant")]
    [InlineData("SELECT @r = @r + S FROM dbo.U ORDER BY -N;", "unary-minus")]
    [InlineData("SELECT @r = @r + S FROM dbo.U ORDER BY CASE WHEN N > 1 THEN 1 ELSE 0 END;", "case")]
    [InlineData("SELECT @r = @r + S FROM dbo.U ORDER BY COALESCE(N, 0);", "coalesce")]
    [InlineData("SELECT @r += S FROM dbo.U ORDER BY UPPER(S);", "scalar-function")]
    [InlineData("SELECT @r = @r + S FROM dbo.U ORDER BY UPPER(S) DESC, N;", "scalar-function")]
    public void FiresOnAnExpressionTheSortCannotBePushedBelow(string sql, string shape)
    {
        var finding = Assert.Single(Scan(sql));
        Assert.Equal(shape, finding.Shape);
        Assert.Equal("dbo.U", finding.TableQualifiedName);
        Assert.Equal("@r", finding.Variable);
    }

    [Theory]
    [InlineData("SELECT @r = @r + S FROM dbo.U ORDER BY N;")]
    [InlineData("SELECT @r = @r + S FROM dbo.U ORDER BY N + 1;")]
    [InlineData("SELECT @r = @r + S FROM dbo.U ORDER BY N - 1;")]
    [InlineData("SELECT @r = @r + S FROM dbo.U ORDER BY N * 2;")]
    [InlineData("SELECT @r = @r + S FROM dbo.U ORDER BY CAST(N AS BIGINT);")]
    [InlineData("SELECT @r = @r + S FROM dbo.U ORDER BY N, UPPER(S);", "first-key-is-a-column")]
    [InlineData("SELECT @r = S FROM dbo.U ORDER BY UPPER(S);")]
    [InlineData("SELECT TOP (2) @r = @r + S FROM dbo.U ORDER BY UPPER(S);")]
    [InlineData("SELECT @r = @r + S FROM dbo.U WHERE S = 'a' ORDER BY UPPER(S);")]
    [InlineData("SELECT @r = @r + S FROM dbo.T ORDER BY UPPER(S);")]
    [InlineData("SELECT @r = @r + S FROM dbo.U a JOIN dbo.U b ON a.K = b.K ORDER BY UPPER(a.S);")]
    [InlineData("SELECT @r = @r + S FROM dbo.U ORDER BY UPPER(@r);")]
    [InlineData("SELECT @r = @r + S FROM dbo.U ORDER BY UPPER('x');")]
    [InlineData("SELECT @r = @r + S FROM dbo.U GROUP BY S ORDER BY UPPER(S);")]
    [InlineData("SELECT S FROM dbo.U ORDER BY UPPER(S);")]
    [InlineData("SELECT @r = @r + S FROM dbo.U ORDER BY ISNULL(N, 0);")]
    public void StaysSilentWhenTheSortIsMappedOrTheShapeIsNotDecidable(string sql, string? ignored = null)
    {
        _ = ignored;
        Assert.Empty(Scan(sql));
    }
}
