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
        + "CREATE TABLE dbo.T (id int NULL, short_text varchar(20) NULL, fixed_text char(10) NULL, amount decimal(10,2) NULL, flag bit NULL, note text NULL, embedding vector(3) NULL, node hierarchyid NULL, shape geometry NULL);";

    [Theory]
    [InlineData("COALESCE(short_text, fixed_text)", "varchar(20)")]
    [InlineData("CASE WHEN NULL > fixed_text THEN short_text ELSE fixed_text END", "char(10)")]
    [InlineData("CASE WHEN fixed_text = fixed_text THEN short_text ELSE fixed_text END", "varchar(20)")]
    [InlineData("IIF(NULL = id AND NULL < id, short_text, fixed_text)", "char(10)")]
    [InlineData("IIF(NULL = id OR id = 1, short_text, fixed_text)", "varchar(20)")]
    [InlineData("CHOOSE(1, short_text, fixed_text)", "varchar(20)")]
    [InlineData("CHOOSE(id, id, amount)", "decimal(12,2)")]
    [InlineData("GREATEST(id, amount)", "decimal(12,2)")]
    [InlineData("LEAST(short_text, fixed_text)", "varchar(20)")]
    [InlineData("GREATEST(note, short_text)", "error 8116")]
    [InlineData("APPLOCK_MODE(short_text, short_text)", "nvarchar(32)")]
    [InlineData("APPLOCK_MODE(short_text, id)", "error 8116")]
    [InlineData("LEAST(node, node)", "unsupported not read: typing of a HierarchyId operand")]
    [InlineData("CHOOSE(id, embedding, embedding)", "unsupported not read: typing of a Vector operand")]
    [InlineData("CASE WHEN 1 = 1 THEN short_text ELSE fixed_text END", "unsupported not evaluated: compiling and running a constant BoundComparison of type code 104 is not read")]
    [InlineData("short_text + CAST('a' AS varchar(5))", "unsupported not evaluated: compiling and running a constant BoundConvert of type code 167 is not read")]
    [InlineData("COALESCE('a' COLLATE Latin1_General_CS_AS, short_text)", "unsupported not evaluated: the step that makes a collated literal constant is not found")]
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
