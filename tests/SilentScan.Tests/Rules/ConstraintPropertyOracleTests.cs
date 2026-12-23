using System.Xml.Linq;
using Microsoft.SqlServer.TransactSql.ScriptDom;
using SilentScan.Core.Catalog;
using SilentScan.Core.Optimizer.Algebrizer;
using SilentScan.Core.Optimizer.Engine.Rules;
using SilentScan.Core.Optimizer.Ir;
using SilentScan.Core.Parsing;
using SilentScan.Core.TypeInference;
using SilentScan.Verify;
using SilentScan.Verify.Deployment;
using SilentScan.Verify.Oracle;

namespace SilentScan.Tests.Rules;

[Trait("Category", "Oracle")]
public sealed class ConstraintPropertyOracleTests : IAsyncLifetime
{
    private const string Schema = "CREATE TABLE dbo.T (Id int NOT NULL PRIMARY KEY, A int NULL, B int NULL, M varchar(max) COLLATE SQL_Latin1_General_CP1_CI_AS NULL, D datetime NULL, F float NULL, G uniqueidentifier NULL, V varchar(20) NULL);";

    private const string Declarations =
        "DECLARE @p int = 5, @q int = 7, @s varchar(5) = 'a', @t varchar(5) = 'b', @f float = 2, @h float = 3, @d datetime = '20250102', @e datetime = '20240304';\n";

    private static readonly SqlServerOptions Options = SqlServerOptions.LocalDockerLatest;

    private readonly string _databaseName = $"{nameof(ConstraintPropertyOracleTests)}_{Guid.NewGuid():N}";

    public async Task InitializeAsync() => await new DatabaseProvisioner(Options).CreateFreshAsync(_databaseName);

    public async Task DisposeAsync() => await new DatabaseProvisioner(Options).DropIfExistsAsync(_databaseName);

    [Fact]
    public async Task A_constraint_contradiction_matches_the_constant_scan_of_the_estimated_plan()
    {
        await new ScriptDeployer(Options).DeployAsync(Schema, _databaseName);
        var catalog = CatalogBuilder.Build([SqlScriptParser.ParseText("schema.sql", Schema)]);
        var capture = new PlanXmlCapture(Options);
        string[] predicates =
        [
            "A + 1 > 0 AND A IS NULL",
            "A = B AND (A = 1 OR B = 2) AND A = 5",
            "((A = 1 AND B = 2) OR (A = 3 AND B = 4)) AND A = 5",
            "A = 1 AND A IS NOT DISTINCT FROM 2",
            "((A = 1 AND A + 0 = 2) OR A = 3) AND A = 5",
            "M = 'a' AND M = 'b'",
            "M = CAST('a' AS varchar(max)) AND M = 'b'",
            "D > '20250101' AND D < '2024-12-31'",
            "G = NEWID() AND G <> NEWID()",
            "F = RAND() AND F <> RAND()",
            "D = GETDATE() AND D <> GETDATE()",
            "G = NEWID() AND G = NEWID()",
            "A = 2 AND EXISTS (SELECT 1 FROM dbo.T AS u WHERE u.A = T.A AND u.A = 1)",
            "A = 1 AND EXISTS (SELECT 1 FROM dbo.T AS u WHERE u.A = T.A AND u.A = 1)",
            "A = 2 AND EXISTS (SELECT TOP (1) u.Id FROM dbo.T AS u WHERE u.A = T.A AND u.A = 1 ORDER BY u.Id)",
            "A = 2 AND NOT EXISTS (SELECT 1 FROM dbo.T AS u WHERE u.A = T.A AND u.A = 1)",
            "D >= '2024-12-31T23:59:59.999' AND D < '20250101'",
        ];
        var mismatches = new List<string>();
        foreach (var predicate in predicates)
        {
            var query = $"SELECT Id FROM dbo.T WHERE {predicate}";
            var parsed = SqlScriptParser.ParseText("query.sql", query + ";");
            var statement = (SelectStatement)((TSqlScript)parsed.Fragment!).Batches[0].Statements[0];
            var bound = SqlAlgebrizer.Bind(statement, catalog);
            var normalized = QueryNormalizer.Normalize(bound.Root, bound.ColRefs, catalog);
            var tool = LogicalPropertyDeriver.Derive(normalized, bound.ColRefs).MaxCardinality == 0L;
            var plan = await capture.CaptureAsync(_databaseName, query + " OPTION (RECOMPILE);");
            var engine = plan.Contains("PhysicalOp=\"Constant Scan\"", StringComparison.Ordinal);
            if (engine != tool)
            {
                mismatches.Add($"{predicate}: engine {engine}, tool {tool}");
            }
        }

        Assert.True(mismatches.Count == 0, string.Join(Environment.NewLine, mismatches));
    }

    [Fact]
    public async Task A_builtin_call_over_variables_matches_only_the_same_call()
    {
        await new ScriptDeployer(Options).DeployAsync(Schema, _databaseName);
        var catalog = CatalogBuilder.Build([SqlScriptParser.ParseText("schema.sql", Schema)]);
        var capture = new PlanXmlCapture(Options);

        (string Column, string Call, string Other)[] cases =
        [
            ("A", "abs(@p)", "abs(@q)"),
            ("A", "ascii(@s)", "ascii(@t)"),
            ("A", "ceiling(@p)", "ceiling(@q)"),
            ("A", "charindex(@s, @t)", "charindex(@t, @s)"),
            ("A", "coalesce(@p, 1)", "coalesce(@q, 1)"),
            ("V", "concat(@s, @t)", "concat(@t, @s)"),
            ("A", "datalength(@s)", "datalength(@t)"),
            ("A", "day(@d)", "day(@e)"),
            ("A", "floor(@p)", "floor(@q)"),
            ("A", "isnull(@p, 1)", "isnull(@q, 1)"),
            ("V", "left(@s, 1)", "left(@t, 1)"),
            ("A", "len(@s)", "len(@t)"),
            ("V", "lower(@s)", "lower(@t)"),
            ("V", "ltrim(@s)", "ltrim(@t)"),
            ("A", "month(@d)", "month(@e)"),
            ("A", "nullif(@p, 1)", "nullif(@q, 1)"),
            ("F", "power(@f, 2)", "power(@f, 3)"),
            ("V", "replace(@s, 'a', 'b')", "replace(@t, 'a', 'b')"),
            ("V", "reverse(@s)", "reverse(@t)"),
            ("V", "right(@s, 1)", "right(@t, 1)"),
            ("A", "round(@p, 0)", "round(@q, 0)"),
            ("V", "rtrim(@s)", "rtrim(@t)"),
            ("A", "sign(@p)", "sign(@q)"),
            ("F", "sqrt(@f)", "sqrt(@h)"),
            ("F", "square(@f)", "square(@h)"),
            ("V", "substring(@s, 1, 1)", "substring(@t, 1, 1)"),
            ("V", "trim(@s)", "trim(@t)"),
            ("V", "upper(@s)", "upper(@t)"),
            ("A", "year(@d)", "year(@e)"),
        ];
        var mismatches = new List<string>();

        foreach (var (predicate, expected) in cases.SelectMany(c => new[]
        {
            ($"{c.Column} = {c.Call} AND {c.Column} <> {c.Call}", true),
            ($"{c.Column} = {c.Call} AND {c.Column} <> {c.Other}", false),
        }))
        {
            var query = $"SELECT Id FROM dbo.T WHERE {predicate}";
            var parsed = SqlScriptParser.ParseText("query.sql", query + ";");
            var statement = (SelectStatement)((TSqlScript)parsed.Fragment!).Batches[0].Statements[0];
            var bound = SqlAlgebrizer.Bind(statement, catalog);
            bound.ColRefs.VariableTypes = new Dictionary<string, SqlType?>(StringComparer.OrdinalIgnoreCase)
            {
                ["@p"] = new SqlType(SqlTypeCategory.Int),
                ["@q"] = new SqlType(SqlTypeCategory.Int),
                ["@s"] = new SqlType(SqlTypeCategory.VarChar, Length: 5),
                ["@t"] = new SqlType(SqlTypeCategory.VarChar, Length: 5),
                ["@f"] = new SqlType(SqlTypeCategory.Float),
                ["@h"] = new SqlType(SqlTypeCategory.Float),
                ["@d"] = new SqlType(SqlTypeCategory.DateTime),
                ["@e"] = new SqlType(SqlTypeCategory.DateTime),
            };
            var normalized = QueryNormalizer.Normalize(bound.Root, bound.ColRefs, catalog);
            var tool = LogicalPropertyDeriver.Derive(normalized, bound.ColRefs).MaxCardinality == 0L;
            var plan = await capture.CaptureAsync(_databaseName, Declarations + query + ";");
            var engine = plan.Contains("PhysicalOp=\"Constant Scan\"", StringComparison.Ordinal);

            if (engine != expected || tool != expected)
            {
                mismatches.Add($"{predicate}: expected {expected}, engine {engine}, tool {tool}");
            }
        }

        Assert.True(mismatches.Count == 0, string.Join(Environment.NewLine, mismatches));
    }

    [Fact]
    public async Task An_implied_conjunct_is_dropped_as_in_the_estimated_plan()
    {
        const string schema =
            "CREATE TABLE dbo.T (Id int NOT NULL PRIMARY KEY, Dd date NULL, Dt datetime NULL, Tm time(3) NULL, Dt2 datetime2(3) NULL, Ofs datetimeoffset(3) NULL, N nvarchar(20) COLLATE SQL_Latin1_General_CP1_CI_AS NULL, C decimal(10,2) NULL, Mo money NULL, F float NULL, R real NULL, Bi varbinary(8) NULL, G uniqueidentifier NULL);";
        await new ScriptDeployer(Options).DeployAsync(schema, _databaseName);
        var catalog = CatalogBuilder.Build([SqlScriptParser.ParseText("schema.sql", schema)]);
        var capture = new PlanXmlCapture(Options);
        (string Column, string Predicate, int Kept)[] cases =
        [
            ("Dd", "Dd > '20250101' AND Dd > '2024-01-01'", 1),
            ("Dd", "Dd > '20250101' AND Dd < '2025-12-31'", 2),
            ("Dt", "Dt >= '2025-01-01T00:00:00.001' AND Dt >= '2025-01-01'", 1),
            ("Dt", "Dt >= '2025-01-01T00:00:00' AND Dt <= '2025-01-01T00:00:00.007'", 2),
            ("Tm", "Tm > '12:00' AND Tm > '13:00'", 1),
            ("Tm", "Tm > '12:00' AND Tm < '13:00'", 2),
            ("Dt2", "Dt2 > '2025-01-01T10:00:00.001' AND Dt2 > '2025-01-01T10:00:00'", 1),
            ("Dt2", "Dt2 > '2025-01-01T10:00:00' AND Dt2 < '2025-01-01T10:00:00.001'", 2),
            ("Ofs", "Ofs > '2025-01-01 10:00 +02:00' AND Ofs > '2025-01-01 09:00 +00:00'", 1),
            ("Ofs", "Ofs > '2025-01-01 10:00 +02:00' AND Ofs < '2025-01-01 09:00 +00:00'", 2),
            ("N", "N > N'b' AND N > N'A'", 1),
            ("N", "N > N'a' AND N < N'C'", 2),
            ("C", "C > 1.5 AND C > 1.25", 1),
            ("C", "C > 1 AND C < 2.5", 2),
            ("Mo", "Mo > $5 AND Mo > 3", 1),
            ("Mo", "Mo > 3 AND Mo < $5", 2),
            ("Mo", "Mo > 3.5 AND Mo > 3", 1),
            ("Mo", "Mo > 3.00001 AND Mo > 3", 1),
            ("F", "F > 1e1 AND F > 2", 1),
            ("F", "F > 2 AND F < 1e1", 2),
            ("R", "R > 2.5 AND R > 1", 1),
            ("R", "R > 1 AND R < 2.5", 2),
            ("Bi", "Bi >= 0x01 AND Bi >= 0x0100", 1),
            ("Bi", "Bi > 0x01 AND Bi < 0x0101", 2),
            ("G", "G > '00000000-0000-0000-0000-010000000000' AND G > 'FF000000-0000-0000-0000-000000000000'", 1),
            ("G", "G > 'FF000000-0000-0000-0000-000000000000' AND G < '00000000-0000-0000-0000-010000000000'", 2),
        ];
        var mismatches = new List<string>();

        foreach (var (column, predicate, kept) in cases)
        {
            var query = $"SELECT Id FROM dbo.T WHERE {predicate}";
            var parsed = SqlScriptParser.ParseText("query.sql", query + ";");
            var statement = (SelectStatement)((TSqlScript)parsed.Fragment!).Batches[0].Statements[0];
            var bound = SqlAlgebrizer.Bind(statement, catalog);
            var root = bound.Root;
            while (root is RelProject project)
            {
                root = project.Child;
            }

            var conjuncts = new List<ScalarOp>();
            ScalarOp.CollectConjuncts(ImpliedConjuncts.Drop(Assert.IsType<RelSelect>(root).Predicate, bound.ColRefs), conjuncts);
            var plan = await capture.CaptureAsync(_databaseName, query + " OPTION (RECOMPILE);");
            var filter = XDocument.Parse(plan).Descendants()
                .Where(element => element.Name.LocalName == "Predicate")
                .Select(element => (string?)element.Elements().First().Attribute("ScalarString"))
                .FirstOrDefault() ?? string.Empty;
            var engine = filter.Split($"[T].[{column}]").Length - 1;

            if (engine != kept || conjuncts.Count != kept)
            {
                mismatches.Add($"{predicate}: expected {kept}, engine {engine} ({filter}), tool {conjuncts.Count}");
            }
        }

        Assert.True(mismatches.Count == 0, string.Join(Environment.NewLine, mismatches));
    }

    [Fact]
    public async Task A_builtin_predicate_is_a_filter_operator_when_the_engine_cannot_push_it()
    {
        const string schema =
            "CREATE TABLE dbo.T (Id int NOT NULL PRIMARY KEY, A int NULL, V varchar(20) NULL, M varchar(max) NULL);";
        await new ScriptDeployer(Options).DeployAsync(schema, _databaseName);
        var catalog = CatalogBuilder.Build([SqlScriptParser.ParseText("schema.sql", schema)]);
        var capture = new PlanXmlCapture(Options);
        (string Predicate, bool Pushed)[] cases =
        [
            ("upper(V) = 'A'", true),
            ("reverse(V) = 'a'", true),
            ("abs(A) = 1", true),
            ("V LIKE '%a%'", true),
            ("CASE WHEN A = 1 THEN 1 ELSE 0 END = 1", true),
            ("isnull(A, 0) = 1", true),
            ("concat(V, 'a') = 'aa'", false),
            ("format(A, 'd') = '1'", false),
            ("object_name(A) = 'T'", false),
            ("upper(M) = 'A'", false),
        ];
        var mismatches = new List<string>();

        foreach (var (predicate, pushed) in cases)
        {
            var query = $"SELECT Id FROM dbo.T WHERE {predicate}";
            var parsed = SqlScriptParser.ParseText("query.sql", query + ";");
            var statement = (SelectStatement)((TSqlScript)parsed.Fragment!).Batches[0].Statements[0];
            var bound = SqlAlgebrizer.Bind(statement, catalog);
            var root = bound.Root;
            while (root is RelProject project)
            {
                root = project.Child;
            }

            var tool = NonSargablePredicatePush.CanPush(Assert.IsType<RelSelect>(root).Predicate, bound.ColRefs);
            var plan = await capture.CaptureAsync(_databaseName, query + " OPTION (RECOMPILE);");
            var engine = !plan.Contains("PhysicalOp=\"Filter\"", StringComparison.Ordinal);

            if (engine != pushed || tool != pushed)
            {
                mismatches.Add($"{predicate}: expected {pushed}, engine {engine}, tool {tool}");
            }
        }

        Assert.True(mismatches.Count == 0, string.Join(Environment.NewLine, mismatches));
    }
}
