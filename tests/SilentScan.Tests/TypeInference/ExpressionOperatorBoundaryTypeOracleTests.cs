using Microsoft.Data.SqlClient;
using Microsoft.SqlServer.TransactSql.ScriptDom;
using SilentScan.Core.Parsing;
using SilentScan.Core.Rules;
using SilentScan.Core.TypeInference;
using SilentScan.Verify;
using SilentScan.Verify.Oracle;

namespace SilentScan.Tests.TypeInference;

[Trait("Category", "Oracle")]
public sealed class ExpressionOperatorBoundaryTypeOracleTests
{
    private static readonly string[] BoundaryTypes =
    [
        "NUMERIC(10,2)", "DECIMAL(1,0)", "DECIMAL(38,0)", "DECIMAL(38,38)", "CHAR(1)", "VARCHAR(8000)", "NCHAR(4000)", "NVARCHAR(4000)",
        "BINARY(1)", "VARBINARY(8000)", "TIME(3)", "DATETIME2(4)", "DATETIMEOFFSET(3)", "SQL_VARIANT", "XML", "ROWVERSION", "SYSNAME",
    ];

    private static readonly string[] CompanionTypes =
    [
        "BIT", "INT", "BIGINT", "DECIMAL(18,4)", "MONEY", "FLOAT", "VARCHAR(10)", "NVARCHAR(10)", "VARCHAR(MAX)", "NVARCHAR(MAX)",
        "VARBINARY(10)", "DATETIME", "DATETIME2(7)", "UNIQUEIDENTIFIER",
    ];

    private static SqlType FromSyntax(string syntax)
    {
        var parser = new TSql160Parser(initialQuotedIdentifiers: true);
        var fragment = parser.Parse(new StringReader($"DECLARE @x {syntax};"), out var errors);
        Assert.Empty(errors);
        var declare = (DeclareVariableStatement)((TSqlScript)fragment).Batches[0].Statements[0];
        return SqlTypeReferenceResolver.Resolve(declare.Declarations[0].DataType, columnCollation: null)!;
    }

    private static async Task<object?> ScalarAsync(string sql)
    {
        await using var connection = new SqlConnection(SqlServerOptions.LocalDocker.BuildConnectionString());
        await connection.OpenAsync();
        await using var command = new SqlCommand(sql, connection);
        return await command.ExecuteScalarAsync();
    }

    [Theory]
    [InlineData("CASE WHEN @v IS NULL THEN @n ELSE @v END")]
    [InlineData("COALESCE(@v, @n)")]
    [InlineData("IIF(@v IS NULL, @n, @v)")]
    [InlineData("CHOOSE(1, @v, @n)")]
    public async Task BranchMergeIntoUnicodeCutsTheLongBranch(string expression)
    {
        var length = await ScalarAsync(
            "DECLARE @v VARCHAR(8000) = REPLICATE('a', 8000), @n NVARCHAR(10) = N'x'; SELECT CAST(LEN(" + expression + ") AS INT);");

        Assert.Equal(4000, length);
    }

    [Fact]
    public async Task BinaryConcatenationCutsAtEightThousandBytes()
    {
        const string Declare = "DECLARE @a VARBINARY(8000) = CAST(REPLICATE(CAST('a' AS VARCHAR(8000)), 8000) AS VARBINARY(8000)); ";

        Assert.Equal(8000, await ScalarAsync(Declare + "SELECT CAST(DATALENGTH(@a + @a) AS INT);"));
        Assert.Equal(16000, await ScalarAsync(Declare + "SELECT CAST(DATALENGTH(CAST(@a AS VARBINARY(MAX)) + @a) AS INT);"));
    }

    [Fact]
    public async Task RowVersionAddedToADecimalAlwaysThrows()
    {
        var error = await Assert.ThrowsAsync<SqlException>(() => ScalarAsync(
            "DECLARE @r ROWVERSION = 0x0000000000000001, @d DECIMAL(18, 4) = 1; SELECT @r + @d;"));

        Assert.Equal(8114, error.Number);
        Assert.Equal(2, await ScalarAsync("DECLARE @r ROWVERSION = 0x0000000000000001, @i INT = 1; SELECT @r + @i;"));
    }

    private static bool AlwaysThrows(OperatorCell cell) =>
        new[] { cell.Left, cell.Right }.Contains("ROWVERSION")
        && new[] { cell.Left, cell.Right }.Any(t => t.StartsWith("DECIMAL", StringComparison.Ordinal) || t.StartsWith("NUMERIC", StringComparison.Ordinal));

    [Fact]
    public async Task ResolvedResultType_NeverDisagreesWithTheEngineForABoundaryOperandType()
    {
        var types = BoundaryTypes.Concat(CompanionTypes).Select(syntax => new AssignProbeType(syntax, [])).ToList();
        var (cells, _) = await new OperatorMatrixGenerator(SqlServerOptions.LocalDocker).GenerateAsync(types);
        var parser = new TSql160Parser(initialQuotedIdentifiers: true);
        var mismatches = new List<string>();
        var compared = 0;
        foreach (var cell in cells.Where(c => (BoundaryTypes.Contains(c.Left) || BoundaryTypes.Contains(c.Right)) && !AlwaysThrows(c)))
        {
            var left = FromSyntax(cell.Left);
            var right = FromSyntax(cell.Right);
            foreach (var ((name, expression), engineText) in OperatorMatrixGenerator.Operators.Zip(cell.Results))
            {
                if (name is "UNION" or "COMPARE" || engineText.StartsWith(OperatorMatrix.ErrorPrefix, StringComparison.Ordinal))
                {
                    continue;
                }

                var fragment = parser.Parse(new StringReader("SELECT " + expression), out var errors);
                Assert.Empty(errors);
                var select = (SelectStatement)((TSqlScript)fragment).Batches[0].Statements[0];
                var scalar = ((SelectScalarExpression)((QuerySpecification)select.QueryExpression).SelectElements[0]).Expression;
                var ours = ExpressionTypeInferencer.Resolve(scalar, e => e is VariableReference v ? (v.Name == "@l" ? left : right) : null, null);
                compared++;
                if (ours is not null && !BuiltinArgumentShapedMatrixTests.Agrees(ours, FromSyntax(engineText)))
                {
                    mismatches.Add($"{cell.Left} {name} {cell.Right}: ours {ours} vs engine {engineText}");
                }
            }
        }

        Assert.True(compared > 1000);
        Assert.True(mismatches.Count == 0, $"{mismatches.Count} operand pairs differ from the engine:\n" + string.Join("\n", mismatches));
    }

    [Theory]
    [InlineData("SELECT LTRIM(CAST('a' AS VARCHAR(5000)), N' ');")]
    [InlineData("SELECT REPLACE(CAST('a' AS VARCHAR(5000)), N'a', N'b');")]
    [InlineData("SELECT REPLACE(CAST('a' AS VARCHAR(100)), CAST('a' AS VARCHAR(MAX)), 'b');")]
    public async Task BuiltinPromotionAndMaxPropagation_MatchesSqlServer(string query)
    {
        var escaped = query.Replace("'", "''", StringComparison.Ordinal);
        var engineTypeName = (string?)await ScalarAsync(
            $"SELECT TOP (1) system_type_name FROM sys.dm_exec_describe_first_result_set(N'{escaped}', NULL, 0);");
        Assert.NotNull(engineTypeName);

        var parser = new TSql160Parser(initialQuotedIdentifiers: true);
        var fragment = parser.Parse(new StringReader(query), out var errors);
        Assert.Empty(errors);
        var select = (SelectStatement)((TSqlScript)fragment).Batches[0].Statements[0];
        var scalar = ((SelectScalarExpression)((QuerySpecification)select.QueryExpression).SelectElements[0]).Expression;
        var ours = ExpressionTypeInferencer.Resolve(
            scalar,
            e => e is ColumnReferenceExpression ? new SqlType(SqlTypeCategory.VarChar, Length: 10) : null,
            null);
        Assert.NotNull(ours);

        var expected = FromSyntax(engineTypeName!);
        Assert.True(BuiltinArgumentShapedMatrixTests.Agrees(ours!, expected), $"Query: {query} | ours: {ours} | engine: {engineTypeName}");
    }
}
