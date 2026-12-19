using Microsoft.Data.SqlClient;
using SilentScan.Core.Predicates;
using SilentScan.Core.Predicates.DynamicSqlValue;
using SilentScan.Core.TypeInference;
using SilentScan.Verify;

namespace SilentScan.Tests.Predicates.DynamicSqlValue;

public sealed class BuiltinRegistryParityOracleTests
{
    private enum ExpectedKind
    {
        Text,
        Null,
        Error,
    }

    private sealed record ProbeCase(
        string Sql,
        string FunctionName,
        BuiltinArgument[] Args,
        SqlType? CastTarget = null,
        bool MustDecline = false);

    [Fact]
    [Trait("Category", "Oracle")]
    public async Task BuiltinRegistry_BoundaryMatrix_MatchesSqlServer2025()
    {
        var site = new SourceSpan("oracle.sql", 1, 1);
        BuiltinArgument Text(string v) => new BuiltinArgument.Text(v);
        BuiltinArgument VarChar(string v) => new BuiltinArgument.Text(v, new SqlType(SqlTypeCategory.VarChar, Length: v.Length));
        BuiltinArgument NVarChar(string v) => new BuiltinArgument.Text(v, new SqlType(SqlTypeCategory.NVarChar, Length: v.Length));
        BuiltinArgument Num(int v) => new BuiltinArgument.Number(v);
        BuiltinArgument Dec(decimal v) => new BuiltinArgument.DecimalValue(v);
        BuiltinArgument Null = new BuiltinArgument.Null();

        var cases = new List<ProbeCase>
        {
            new("SELECT UPPER(NULL)", "UPPER", [Null]),
            new("SELECT LOWER(NULL)", "LOWER", [Null]),
            new("SELECT LTRIM(NULL)", "LTRIM", [Null]),
            new("SELECT RTRIM(NULL)", "RTRIM", [Null]),
            new("SELECT LTRIM(123)", "LTRIM", [Num(123)]),
            new("SELECT UPPER(123)", "UPPER", [Num(123)]),
            new("SELECT TRIM(NULL)", "TRIM", [Null]),
            new("SELECT TRIM('x' FROM NULL)", "TRIM", [Text("x"), Null]),
            new("SELECT TRIM(NULL FROM 'abc')", "TRIM", [Null, Text("abc")]),
            new("SELECT TRIM('A' FROM 'aXa')", "TRIM", [Text("A"), Text("aXa")], MustDecline: true),
            new("SELECT TRIM('' FROM '  a  ')", "TRIM", [Text(""), Text("  a  ")], MustDecline: true),
            new("SELECT RIGHT(N'a\U0001F600b' COLLATE Latin1_General_100_CI_AS_SC, 2)", "RIGHT", [Text("a\U0001F600b"), Num(2)], MustDecline: true),
            new("SELECT SUBSTRING(N'a\U0001F600b' COLLATE Latin1_General_100_CI_AS_SC, 2, 1)", "SUBSTRING", [Text("a\U0001F600b"), Num(2), Num(1)], MustDecline: true),
            new("SELECT STUFF(N'a\U0001F600b' COLLATE Latin1_General_100_CI_AS_SC, 2, 1, N'x')", "STUFF", [Text("a\U0001F600b"), Num(2), Num(1), Text("x")], MustDecline: true),
            new("SELECT LEFT('abc', -1)", "LEFT", [Text("abc"), Num(-1)]),
            new("SELECT LEFT('abc', 0)", "LEFT", [Text("abc"), Num(0)]),
            new("SELECT LEFT('abc', NULL)", "LEFT", [Text("abc"), Null]),
            new("SELECT LEFT(NULL, 2)", "LEFT", [Null, Num(2)]),
            new("SELECT RIGHT('abc', -1)", "RIGHT", [Text("abc"), Num(-1)]),
            new("SELECT RIGHT('abc', 0)", "RIGHT", [Text("abc"), Num(0)]),
            new("SELECT RIGHT('abc', NULL)", "RIGHT", [Text("abc"), Null]),
            new("SELECT SUBSTRING('abc', 0, 2)", "SUBSTRING", [Text("abc"), Num(0), Num(2)]),
            new("SELECT SUBSTRING('abc', -1, 3)", "SUBSTRING", [Text("abc"), Num(-1), Num(3)]),
            new("SELECT SUBSTRING('abc', 2, -1)", "SUBSTRING", [Text("abc"), Num(2), Num(-1)]),
            new("SELECT SUBSTRING('abc', 2, 0)", "SUBSTRING", [Text("abc"), Num(2), Num(0)]),
            new("SELECT SUBSTRING('abc', NULL, 2)", "SUBSTRING", [Text("abc"), Null, Num(2)]),
            new("SELECT REPLACE('abc', '', 'x')", "REPLACE", [Text("abc"), Text(""), Text("x")]),
            new("SELECT REPLACE('abc', NULL, 'x')", "REPLACE", [Text("abc"), Null, Text("x")]),
            new("SELECT REPLACE(12345, 23, 99)", "REPLACE", [Num(12345), Num(23), Num(99)]),
            new("SELECT TRANSLATE('abc', 'ab', 'xy')", "TRANSLATE", [Text("abc"), Text("ab"), Text("xy")]),
            new("SELECT TRANSLATE('abc', 'ab', 'x')", "TRANSLATE", [Text("abc"), Text("ab"), Text("x")]),
            new("SELECT TRANSLATE('abc', NULL, 'x')", "TRANSLATE", [Text("abc"), Null, Text("x")]),
            new("SELECT SPACE(-1)", "SPACE", [Num(-1)]),
            new("SELECT SPACE(0)", "SPACE", [Num(0)]),
            new("SELECT SPACE(NULL)", "SPACE", [Null]),
            new("SELECT REPLICATE('a', -1)", "REPLICATE", [Text("a"), Num(-1)]),
            new("SELECT REPLICATE('a', 0)", "REPLICATE", [Text("a"), Num(0)]),
            new("SELECT REPLICATE('a', NULL)", "REPLICATE", [Text("a"), Null]),
            new("SELECT REVERSE(NULL)", "REVERSE", [Null]),
            new("SELECT REVERSE(123)", "REVERSE", [Num(123)]),
            new("SELECT PARSENAME('a.b.c.d.e', 1)", "PARSENAME", [Text("a.b.c.d.e"), Num(1)]),
            new("SELECT PARSENAME('a.b', 0)", "PARSENAME", [Text("a.b"), Num(0)]),
            new("SELECT PARSENAME('a.b', -1)", "PARSENAME", [Text("a.b"), Num(-1)]),
            new("SELECT PARSENAME('a.b', 5)", "PARSENAME", [Text("a.b"), Num(5)]),
            new("SELECT PARSENAME('dbo.tbl', 1)", "PARSENAME", [Text("dbo.tbl"), Num(1)]),
            new("SELECT PARSENAME('a.[b.c].d', 2)", "PARSENAME", [Text("a.[b.c].d"), Num(2)]),
            new("SELECT PARSENAME('a.[b]]c].d', 2)", "PARSENAME", [Text("a.[b]]c].d"), Num(2)]),
            new("SELECT PARSENAME('a.\"b\"\"c\".d', 2)", "PARSENAME", [Text("a.\"b\"\"c\".d"), Num(2)]),
            new("SELECT PARSENAME('a.b.', 1)", "PARSENAME", [Text("a.b."), Num(1)]),
            new("SELECT PARSENAME('a.[b', 1)", "PARSENAME", [Text("a.[b"), Num(1)]),
            new("SELECT STRING_ESCAPE('a\"b', 'json')", "STRING_ESCAPE", [Text("a\"b"), Text("json")]),
            new("SELECT STRING_ESCAPE('a\"b', 'xml')", "STRING_ESCAPE", [Text("a\"b"), Text("xml")]),
            new("SELECT STRING_ESCAPE('', 'json')", "STRING_ESCAPE", [Text(""), Text("json")]),
            new("SELECT STRING_ESCAPE(NULL, 'json')", "STRING_ESCAPE", [Null, Text("json")]),
            new("SELECT UNISTR(NULL)", "UNISTR", [Null]),
            new("SELECT UNISTR(N'\\0041')", "UNISTR", [NVarChar("\\0041")]),
            new("SELECT UNISTR('\\0041')", "UNISTR", [VarChar("\\0041")]),
            new("SELECT CHAR(128)", "CHAR", [Num(128)]),
            new("SELECT NCHAR(128)", "NCHAR", [Num(128)]),
            new("SELECT SPACE(8001)", "SPACE", [Num(8001)]),
            new("SELECT REPLICATE('a', 8001)", "REPLICATE", [VarChar("a"), Num(8001)]),
            new("SELECT REPLICATE(N'a', 4001)", "REPLICATE", [NVarChar("a"), Num(4001)]),
            new("SELECT STR(123.456, 6, 2)", "STR", [Dec(123.456m), Num(6), Num(2)]),
            new("SELECT STR(1.5, 25, 20)", "STR", [Dec(1.5m), Num(25), Num(20)]),
            new("SELECT CAST(123.45 AS VARCHAR(10))", "CAST", [Dec(123.45m)], new SqlType(SqlTypeCategory.VarChar, Length: 10)),
            new("SELECT CONCAT(NULL, NULL)", "CONCAT", [Null, Null]),
            new("SELECT CONCAT('a', NULL, 12)", "CONCAT", [Text("a"), Null, Num(12)]),
            new("SELECT CONCAT_WS(',', NULL, NULL)", "CONCAT_WS", [Text(","), Null, Null]),
            new("SELECT CONCAT_WS(NULL, 'a', 'b')", "CONCAT_WS", [Null, Text("a"), Text("b")]),
            new("SELECT CONCAT_WS(',', 'a', NULL, 'b')", "CONCAT_WS", [Text(","), Text("a"), Null, Text("b")]),
            new("SELECT ISNULL(NULL, 'b')", "ISNULL", [Null, Text("b")]),
            new("SELECT ISNULL(NULL, 123)", "ISNULL", [Null, Num(123)]),
            new("SELECT ISNULL('a', 'b')", "ISNULL", [Text("a"), Text("b")]),
            new("SELECT CHOOSE(0, 'a', 'b')", "CHOOSE", [Num(0), Text("a"), Text("b")]),
            new("SELECT CHOOSE(-1, 'a', 'b')", "CHOOSE", [Num(-1), Text("a"), Text("b")]),
            new("SELECT CHOOSE(3, 'a', 'b')", "CHOOSE", [Num(3), Text("a"), Text("b")]),
            new("SELECT CHOOSE(NULL, 'a', 'b')", "CHOOSE", [Null, Text("a"), Text("b")]),
            new("SELECT QUOTENAME('a', NULL)", "QUOTENAME", [Text("a"), Null]),
            new("SELECT QUOTENAME(NULL, '[')", "QUOTENAME", [Null, Text("[")]),
            new("SELECT QUOTENAME('a', 'xx')", "QUOTENAME", [Text("a"), Text("xx")]),
            new("SELECT QUOTENAME('abc', CHAR(0))", "QUOTENAME", [Text("abc"), Text("\0")]),
            new("SELECT CHAR(-1)", "CHAR", [Num(-1)]),
            new("SELECT CHAR(256)", "CHAR", [Num(256)]),
            new("SELECT NCHAR(-1)", "NCHAR", [Num(-1)]),
            new("SELECT NCHAR(65536)", "NCHAR", [Num(65536)]),
            new("SELECT STR(123, 2)", "STR", [Num(123), Num(2)]),
            new("SELECT STR(123, -1)", "STR", [Num(123), Num(-1)]),
            new("SELECT STR(123, 0)", "STR", [Num(123), Num(0)]),
            new("SELECT STR(NULL, 5)", "STR", [Null, Num(5)]),
            new("SELECT STUFF('abcd', 0, 1, 'x')", "STUFF", [Text("abcd"), Num(0), Num(1), Text("x")]),
            new("SELECT STUFF('abcd', 5, 1, 'x')", "STUFF", [Text("abcd"), Num(5), Num(1), Text("x")]),
            new("SELECT STUFF('abcd', 2, -1, 'x')", "STUFF", [Text("abcd"), Num(2), Num(-1), Text("x")]),
            new("SELECT STUFF('abcd', 2, 1, NULL)", "STUFF", [Text("abcd"), Num(2), Num(1), Null]),
            new("SELECT CAST(NULL AS VARCHAR(10))", "CAST", [Null], new SqlType(SqlTypeCategory.VarChar, Length: 10)),
            new("SELECT CAST(123 AS VARCHAR(10))", "CAST", [Num(123)], new SqlType(SqlTypeCategory.VarChar, Length: 10)),
            new("SELECT CAST(123 AS CHAR(5))", "CAST", [Num(123)], new SqlType(SqlTypeCategory.Char, Length: 5)),
        };

        await using var connection = new SqlConnection(SqlServerOptions.LocalDockerLatest.BuildConnectionString());
        await connection.OpenAsync();

        var mismatches = new List<string>();
        foreach (var c in cases)
        {
            ExpectedKind sqlKind;
            string? sqlText = null;
            try
            {
                await using var cmd = new SqlCommand(c.Sql, connection);
                var val = await cmd.ExecuteScalarAsync();
                if (val is null or DBNull)
                {
                    sqlKind = ExpectedKind.Null;
                }
                else
                {
                    sqlKind = ExpectedKind.Text;
                    sqlText = Convert.ToString(val, System.Globalization.CultureInfo.InvariantCulture);
                }
            }
            catch
            {
                sqlKind = ExpectedKind.Error;
            }

            BuiltinFoldResult scanResult;
            try
            {
                scanResult = c.CastTarget is not null
                    ? BuiltinRegistry.FoldCastOrConvert(c.CastTarget, c.Args[0], site)
                    : BuiltinRegistry.Fold(new BuiltinCall(c.FunctionName, c.Args, site));
            }
            catch (Exception ex)
            {
                mismatches.Add($"{c.Sql} => CRASH:{ex.GetType().Name}:{ex.Message}");
                continue;
            }

            if (c.MustDecline)
            {
                if (scanResult is not BuiltinFoldResult.Fail)
                {
                    mismatches.Add($"{c.Sql} => the engine result depends on collation or character-set matching, SCAN=[{scanResult}]");
                }

                continue;
            }

            if (sqlKind == ExpectedKind.Text)
            {
                if (c.FunctionName == "CHAR" && scanResult is BuiltinFoldResult.Fail { Reason: "non-literal-expression:char-collation-sensitive" })
                {
                    continue;
                }

                if (scanResult is not BuiltinFoldResult.Ok { Pieces: [TemplatePiece.Lit lit] } || lit.Text != sqlText)
                {
                    mismatches.Add($"{c.Sql} => SQL=[TEXT:{sqlText}] vs SCAN=[{scanResult}]");
                }
            }
            else if (scanResult is not BuiltinFoldResult.Fail
                && !(c.FunctionName == "PARSENAME" && scanResult is BuiltinFoldResult.Ok { Pieces: [TemplatePiece.Hole] }))
            {
                mismatches.Add($"{c.Sql} => SQL=[{sqlKind}] vs SCAN=[{scanResult}]");
            }
        }

        Assert.Empty(mismatches);
    }
}
