using Microsoft.SqlServer.TransactSql.ScriptDom;
using SilentScan.Core.Catalog;
using SilentScan.Core.Optimizer.Algebrizer;
using SilentScan.Core.Optimizer.Ir;
using SilentScan.Core.Parsing;
using SilentScan.Core.TypeInference;

namespace SilentScan.Tests.TypeInference;

public sealed class ExpressionTypeFoldingTests
{
    private const string Ddl = "CREATE TYPE dbo.Alias FROM varchar(30) NOT NULL;\nGO\n"
        + "CREATE TABLE dbo.T (id int NULL, short_text varchar(20) NULL, fixed_text char(10) NULL, amount decimal(10,2) NULL, flag bit NULL, note text NULL);";

    [Theory]
    [InlineData("COALESCE('a', short_text)", "varchar(1)")]
    [InlineData("COALESCE(short_text, 'a')", "varchar(20)")]
    [InlineData("COALESCE(NULL, 'ab')", "varchar(2)")]
    [InlineData("COALESCE(LEN('abc') * 2, amount)", "decimal(12,2)")]
    [InlineData("COALESCE(LEN('abc') * 2, id)", "int")]
    [InlineData("COALESCE(LEFT('', 9000), short_text)", "varchar(1)")]
    [InlineData("CASE WHEN NULL > fixed_text THEN REPLICATE(short_text, id) ELSE fixed_text END", "char(10)")]
    [InlineData("CASE WHEN fixed_text = fixed_text THEN short_text ELSE fixed_text END", "varchar(20)")]
    [InlineData("CASE WHEN 1 = 1 THEN 'a' ELSE short_text END", "varchar(1)")]
    [InlineData("CASE WHEN 1 = 2 THEN 'a' ELSE short_text END", "varchar(20)")]
    [InlineData("CASE WHEN 'b' > 'a' THEN 'x' ELSE short_text END", "varchar(1)")]
    [InlineData("IIF(1 = 1 AND id = 1, 'a', short_text)", "varchar(20)")]
    [InlineData("IIF(1 = 2 AND id = 1, 'a', short_text)", "varchar(20)")]
    [InlineData("IIF(1 = 1 OR id = 1, 'a', short_text)", "varchar(1)")]
    [InlineData("IIF(NOT 1 = 2, 'a', short_text)", "varchar(1)")]
    [InlineData("IIF(1 / 0 = 1, 'a', short_text)", "varchar(20)")]
    [InlineData("CHOOSE(1, 'a', short_text)", "varchar(20)")]
    [InlineData("CHOOSE(id, 1, 2.5)", "decimal(2,1)")]
    [InlineData("GREATEST(1, amount)", "decimal(10,2)")]
    [InlineData("LEAST(short_text, N'abc')", "nvarchar(20)")]
    [InlineData("GREATEST(note, 'a')", "error 8116")]
    [InlineData("APPLOCK_MODE('a', 'b')", "nvarchar(32)")]
    [InlineData("APPLOCK_MODE('a', 1)", "error 8116")]
    [InlineData("CAST(id AS varchar(8000))", "varchar(8000)")]
    [InlineData("CAST(id AS varchar(8001))", "error 131")]
    [InlineData("CAST(id AS nvarchar(4000))", "nvarchar(4000)")]
    [InlineData("CAST(id AS nvarchar(4001))", "error 131")]
    [InlineData("CAST(id AS varchar(0))", "error 1001")]
    [InlineData("CAST(id AS decimal(38,0))", "decimal(38,0)")]
    [InlineData("CAST(id AS decimal(39,0))", "error 2717")]
    [InlineData("CAST(id AS decimal(10,11))", "error 192")]
    [InlineData("CAST(short_text AS time(8))", "error 1002")]
    [InlineData("CAST(id AS dbo.Alias)", "error 243")]
    [InlineData("TRY_CONVERT(dbo.Alias, id)", "error 243")]
    [InlineData("-2147483648 + 1", "int")]
    [InlineData("-2147483648 * 2", "decimal(12,0)")]
    [InlineData("-(flag) % COALESCE(1, id)", "int")]
    public void TheDerivedTypeFollowsTheEngine(string expression, string expected) => Assert.Equal(expected, Derive(expression));

    private static string Derive(string expression)
    {
        var catalog = CatalogBuilder.Build([SqlScriptParser.ParseText("ddl.sql", Ddl)]);
        var parsed = SqlScriptParser.ParseText("q.sql", $"SELECT {expression} AS x FROM dbo.T;");
        var select = (SelectStatement)((TSqlScript)parsed.Fragment!).Batches[0].Statements[0];
        var bound = SqlAlgebrizer.Bind(select, catalog);
        var projected = Projected(bound.Root, bound.ColRefs);
        var derived = ScalarTypeBinder.DeriveType(projected, bound.ColRefs, BindSession.For(catalog));
        if (derived.Unsupported is { } missing)
        {
            return $"unsupported {missing}";
        }

        if (derived.Refused)
        {
            return $"error {derived.ErrorNumber}";
        }

        var type = derived.Type!;
        var name = type.Category.ToString().ToLowerInvariant();
        return type.Category switch
        {
            SqlTypeCategory.Char or SqlTypeCategory.VarChar => $"{name}({type.Length})",
            SqlTypeCategory.NVarChar => $"{name}({type.Length})",
            SqlTypeCategory.Decimal => $"{name}({type.Precision},{type.Scale ?? 0})",
            _ => name,
        };
    }

    private static ScalarOp Projected(RelOp root, ColRefTable colRefs)
    {
        var project = Assert.IsType<RelProject>(root);
        return project.Assignments.Count > 0
            ? project.Assignments[^1].Expression
            : colRefs.Get(project.OutputCols[0]).DefiningExpression!;
    }
}
