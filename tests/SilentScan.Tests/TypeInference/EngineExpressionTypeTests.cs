using System.Runtime.CompilerServices;
using Microsoft.SqlServer.TransactSql.ScriptDom;
using SilentScan.Core.Catalog;
using SilentScan.Core.Optimizer.Algebrizer;
using SilentScan.Core.Optimizer.Ir;
using SilentScan.Core.Parsing;
using SilentScan.Core.TypeInference;

namespace SilentScan.Tests.TypeInference;

public sealed class EngineExpressionTypeTests
{
    private const string Collation = "SQL_Latin1_General_CP1_CI_AS";

    private const string RecordedName = "engine-expression-types.txt";

    private const string PredicateAccepted = "predicate accepted";

    private static readonly string[] Types =
    [
        "bit", "tinyint", "smallint", "int", "bigint", "decimal(10,2)", "numeric(18,6)", "money", "smallmoney", "real", "float",
        "date", "time(7)", "datetime", "smalldatetime", "datetime2(7)", "datetimeoffset(7)",
        "char(10)", "varchar(20)", "varchar(max)", "nchar(10)", "nvarchar(20)", "nvarchar(max)", "text", "ntext",
        "binary(8)", "varbinary(20)", "varbinary(max)", "image", "rowversion", "uniqueidentifier", "sql_variant", "xml",
    ];

    private static readonly string[] PairTemplates =
    [
        "{0} + {1}", "{0} - {1}", "{0} * {1}", "{0} / {1}", "{0} % {1}", "{0} & {1}", "{0} | {1}", "{0} ^ {1}",
        "CASE WHEN {0} IS NULL THEN {0} ELSE {1} END", "COALESCE({0}, {1})", "ISNULL({0}, {1})", "CONCAT({0}, {1})",
    ];

    private static readonly string[] PairPredicates = ["{0} = {1}", "{0} <> {1}", "{0} < {1}", "{0} >= {1}"];

    private static readonly string[] UnaryTemplates =
    [
        "-{0}", "{0} + 1", "{0} * 2.50", "{0} + 'ab'", "{0} + N'ab'", "ISNULL({0}, NULL)", "ISNULL(NULL, {0})", "ISNULL({0}, 0)",
        "LEN({0})", "DATALENGTH({0})", "UPPER({0})", "LOWER({0})", "LTRIM({0})", "RTRIM({0})", "TRIM({0})", "REVERSE({0})",
        "SUBSTRING({0}, 1, 3)", "LEFT({0}, 3)", "RIGHT({0}, 3)", "REPLACE({0}, 'a', 'bb')", "STUFF({0}, 1, 1, 'x')",
        "REPLICATE({0}, 2)", "CHARINDEX('a', {0})", "PATINDEX('%a%', {0})", "QUOTENAME({0})", "ASCII({0})", "UNICODE({0})",
        "CHAR({0})", "NCHAR({0})", "SPACE({0})", "STR({0})", "ISNUMERIC({0})", "ABS({0})", "SIGN({0})", "ROUND({0}, 1)",
        "CEILING({0})", "FLOOR({0})", "SQRT({0})", "POWER({0}, 2)", "EXP({0})", "LOG({0})", "YEAR({0})", "MONTH({0})",
        "DAY({0})", "DATEPART(day, {0})", "DATENAME(month, {0})", "DATEDIFF(day, {0}, {0})", "DATEADD(day, 1, {0})",
        "EOMONTH({0})", "FORMAT({0}, 'N2')", "COUNT({0})", "SUM({0})", "AVG({0})", "MIN({0})", "MAX({0})",
        "NULLIF({0}, {0})", "{0} COLLATE Latin1_General_BIN2",
    ];

    private static readonly string[] UnaryPredicates =
    [
        "{0} IS NULL", "{0} IS NOT NULL", "{0} LIKE 'a%'", "{0} IN (1, 2)", "{0} IN ('a', 'b')", "{0} BETWEEN 1 AND 5", "{0} = 1", "{0} = 'a'", "{0} = N'a'",
    ];

    private static readonly string[] Standalone =
    [
        "1", "1.50", "1e0", "$1", "'a'", "N'a'", "0x01", "NULL", "1 + 2", "1 + 1.50", "'a' + 'b'", "'a' + N'b'", "-5", "-1.5",
        "ISNULL(NULL, NULL)", "GETDATE()", "SYSDATETIME()", "NEWID()", "RAND()", "PI()", "CURRENT_TIMESTAMP",
    ];

    private static readonly Lazy<IReadOnlyDictionary<string, string>> Answers = new(Run);

    private static string Column(int type) => $"c{type}";

    [Fact]
    public void EveryExpressionGetsTheTypeOrErrorTheEngineRecorded()
    {
        var recorded = Recorded();
        Assert.Equal(recorded.Keys.Order(StringComparer.Ordinal), Answers.Value.Keys.Order(StringComparer.Ordinal));
        var wrong = recorded
            .Where(item => Answers.Value[item.Key] != item.Value)
            .Select(item => $"{item.Key}: engine {item.Value}, derived {Answers.Value[item.Key]}")
            .ToList();
        Assert.True(wrong.Count == 0, $"{wrong.Count} differ: {string.Join("; ", wrong.Take(10))}");
    }

    private static Dictionary<string, string> Recorded([CallerFilePath] string path = "") =>
        File.ReadLines(Path.Combine(Path.GetDirectoryName(path)!, RecordedName))
            .Select(line => line.Split('\t'))
            .SelectMany(parts => parts.Skip(1).Select(sql => (Sql: sql, Answer: parts[0])))
            .ToDictionary(item => item.Sql, item => item.Answer, StringComparer.Ordinal);

    private static Dictionary<string, string> Run()
    {
        var columns = string.Join(", ", Types.Select((type, index) => $"{Column(index)} {type}{(type == "rowversion" ? string.Empty : " NULL")}"));
        var catalog = CatalogBuilder.Build([SqlScriptParser.ParseText("ddl.sql", $"CREATE TABLE dbo.T ({columns});")]);
        var cases = new List<(string Sql, bool Predicate)>();
        for (var first = 0; first < Types.Length; first++)
        {
            cases.AddRange(UnaryTemplates.Select(template => (string.Format(System.Globalization.CultureInfo.InvariantCulture, template, Column(first)), false)));
            cases.AddRange(UnaryPredicates.Select(template => (string.Format(System.Globalization.CultureInfo.InvariantCulture, template, Column(first)), true)));
            for (var second = 0; second < Types.Length; second++)
            {
                cases.AddRange(PairTemplates.Select(template => (string.Format(System.Globalization.CultureInfo.InvariantCulture, template, Column(first), Column(second)), false)));
                cases.AddRange(PairPredicates.Select(template => (string.Format(System.Globalization.CultureInfo.InvariantCulture, template, Column(first), Column(second)), true)));
            }

            cases.AddRange(Types.Where(type => type != "rowversion").Select(type => ($"CAST({Column(first)} AS {type})", false)));
        }

        cases.AddRange(Standalone.Select(sql => (sql, false)));
        return cases.Distinct().ToDictionary(item => item.Sql, item => Evaluate(item.Sql, item.Predicate, catalog), StringComparer.Ordinal);
    }

    private static string Evaluate(string expression, bool predicate, DatabaseCatalog catalog)
    {
        var sql = predicate ? $"SELECT 1 AS one FROM dbo.T WHERE {expression};" : $"SELECT {expression} AS x FROM dbo.T;";
        var parsed = SqlScriptParser.ParseText("q.sql", sql);
        var select = (SelectStatement)((TSqlScript)parsed.Fragment!).Batches[0].Statements[0];
        var bound = SqlAlgebrizer.Bind(select, catalog);
        var finder = new Finder(predicate);
        var op = finder.Find(bound.Root, bound.ColRefs);
        if (op is null)
        {
            return "unbound";
        }

        var derived = ScalarTypeBinder.DeriveType(op, bound.ColRefs, BindSession.For(catalog));
        if (derived.Unsupported is { } missing)
        {
            return $"unsupported {missing}";
        }

        if (derived.Refused)
        {
            return $"error {derived.ErrorNumber}";
        }

        return predicate && derived.Type?.Category == SqlTypeCategory.Bit ? PredicateAccepted : Describe(derived.Type);
    }

    private static string Describe(SqlType? type)
    {
        if (type is null)
        {
            return "unknown";
        }

        var name = type.Category switch
        {
            SqlTypeCategory.SqlVariant => "sql_variant",
            _ => type.Category.ToString().ToLowerInvariant(),
        };
        var collation = type.Collation?.Name is { } own && own != Collation ? $" {own}" : string.Empty;
        return type.Category switch
        {
            SqlTypeCategory.Char or SqlTypeCategory.VarChar or SqlTypeCategory.NChar or SqlTypeCategory.NVarChar => $"{name}({Size(type)}){collation}",
            SqlTypeCategory.Binary or SqlTypeCategory.VarBinary => $"{name}({Size(type)})",
            SqlTypeCategory.Text or SqlTypeCategory.NText => $"{name}{collation}",
            SqlTypeCategory.Decimal => $"{name}({type.Precision},{type.Scale ?? 0})",
            SqlTypeCategory.Time or SqlTypeCategory.DateTime2 or SqlTypeCategory.DateTimeOffset => $"{name}({type.Scale ?? 7})",
            _ => name,
        };
    }

    private static string Size(SqlType type) =>
        type.IsMax ? "max" : type.Length?.ToString(System.Globalization.CultureInfo.InvariantCulture) ?? "?";

    private sealed class Finder(bool predicate)
    {
        public ScalarOp? Find(RelOp op, ColRefTable colRefs) => op switch
        {
            RelSelect select when predicate => select.Predicate,
            RelProject project when !predicate && project.Assignments.Count > 0 => project.Assignments[^1].Expression,
            RelProject project when !predicate && project.OutputCols.Count == 1 => Column(project.OutputCols[0], colRefs),
            RelProject project => Find(project.Child, colRefs),
            RelSelect select => Find(select.Child, colRefs),
            RelSort sort => Find(sort.Child, colRefs),
            RelTop top => Find(top.Child, colRefs),
            RelGroupBy group when !predicate && group.OutputCols.Count == 1 => Column(group.OutputCols[0], colRefs),
            _ => null,
        };

        private static ScalarOp Column(ColRefId id, ColRefTable colRefs) => colRefs.Get(id).DefiningExpression ?? new ScaColRef(id);
    }
}
