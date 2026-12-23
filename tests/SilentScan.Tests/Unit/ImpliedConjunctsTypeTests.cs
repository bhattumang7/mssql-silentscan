using Microsoft.SqlServer.TransactSql.ScriptDom;
using SilentScan.Core.Catalog;
using SilentScan.Core.Optimizer.Algebrizer;
using SilentScan.Core.Optimizer.Ir;
using SilentScan.Core.Parsing;

namespace SilentScan.Tests.Unit;

public sealed class ImpliedConjunctsTypeTests
{
    private const string Schema = "CREATE TABLE dbo.T (Id int NOT NULL PRIMARY KEY, Dd date NULL, Dt datetime NULL, Tm time(3) NULL, Dt2 datetime2(3) NULL, Ofs datetimeoffset(3) NULL, N nvarchar(20) COLLATE SQL_Latin1_General_CP1_CI_AS NULL, C decimal(10,2) NULL, Mo money NULL, F float NULL, R real NULL, Bi varbinary(8) NULL, G uniqueidentifier NULL);";

    [Theory]
    [InlineData("Dd > '20250101' AND Dd > '2024-01-01'", 1)]
    [InlineData("Dd > '20250101' AND Dd < '2025-12-31'", 2)]
    [InlineData("Dt >= '2025-01-01T00:00:00.001' AND Dt >= '2025-01-01'", 1)]
    [InlineData("Dt >= '2025-01-01T00:00:00' AND Dt <= '2025-01-01T00:00:00.007'", 2)]
    [InlineData("Tm > '12:00' AND Tm > '13:00'", 1)]
    [InlineData("Tm > '12:00' AND Tm < '13:00'", 2)]
    [InlineData("Dt2 > '2025-01-01T10:00:00.001' AND Dt2 > '2025-01-01T10:00:00'", 1)]
    [InlineData("Dt2 > '2025-01-01T10:00:00' AND Dt2 < '2025-01-01T10:00:00.001'", 2)]
    [InlineData("Ofs > '2025-01-01 10:00 +02:00' AND Ofs > '2025-01-01 09:00 +00:00'", 1)]
    [InlineData("Ofs > '2025-01-01 10:00 +02:00' AND Ofs < '2025-01-01 09:00 +00:00'", 2)]
    [InlineData("N > N'b' AND N > N'A'", 1)]
    [InlineData("N > N'a' AND N < N'C'", 2)]
    [InlineData("C > 1.5 AND C > 1.25", 1)]
    [InlineData("C > 1 AND C < 2.5", 2)]
    [InlineData("Mo > $5 AND Mo > 3", 1)]
    [InlineData("Mo > 3 AND Mo < $5", 2)]
    [InlineData("Mo > 3.5 AND Mo > 3", 1)]
    [InlineData("Mo > 3.00001 AND Mo > 3", 1)]
    [InlineData("F > 1e1 AND F > 2", 1)]
    [InlineData("F > 2 AND F < 1e1", 2)]
    [InlineData("R > 2.5 AND R > 1", 1)]
    [InlineData("R > 1 AND R < 2.5", 2)]
    [InlineData("Bi >= 0x01 AND Bi >= 0x0100", 1)]
    [InlineData("Bi > 0x01 AND Bi < 0x0101", 2)]
    [InlineData("G > '00000000-0000-0000-0000-010000000000' AND G > 'FF000000-0000-0000-0000-000000000000'", 1)]
    [InlineData("G > 'FF000000-0000-0000-0000-000000000000' AND G < '00000000-0000-0000-0000-010000000000'", 2)]
    public void A_conjunct_implied_in_the_column_type_is_dropped(string predicate, int kept)
    {
        var catalog = CatalogBuilder.Build([SqlScriptParser.ParseText("schema.sql", Schema)]);
        var parsed = SqlScriptParser.ParseText("query.sql", $"SELECT Id FROM dbo.T WHERE {predicate};");
        var statement = (SelectStatement)((TSqlScript)parsed.Fragment!).Batches[0].Statements[0];
        var bound = SqlAlgebrizer.Bind(statement, catalog);

        var conjuncts = new List<ScalarOp>();
        ScalarOp.CollectConjuncts(ImpliedConjuncts.Drop(Predicate(bound.Root), bound.ColRefs), conjuncts);

        Assert.Equal(kept, conjuncts.Count);
    }

    [Theory]
    [InlineData("C = 2 AND EXISTS (SELECT 1 FROM dbo.T AS u WHERE u.C = T.C AND u.C = 1)", true)]
    [InlineData("C = 1 AND EXISTS (SELECT 1 FROM dbo.T AS u WHERE u.C = T.C AND u.C = 1)", false)]
    [InlineData("C = 2 AND EXISTS (SELECT TOP (1) u.Id FROM dbo.T AS u WHERE u.C = T.C AND u.C = 1 ORDER BY u.Id)", true)]
    [InlineData("C = 2 AND NOT EXISTS (SELECT 1 FROM dbo.T AS u WHERE u.C = T.C AND u.C = 1)", false)]
    public void An_existence_test_that_contradicts_the_outer_filter_is_empty(string predicate, bool empty)
    {
        var catalog = CatalogBuilder.Build([SqlScriptParser.ParseText("schema.sql", Schema)]);
        var parsed = SqlScriptParser.ParseText("query.sql", $"SELECT Id FROM dbo.T WHERE {predicate};");
        var statement = (SelectStatement)((TSqlScript)parsed.Fragment!).Batches[0].Statements[0];
        var bound = SqlAlgebrizer.Bind(statement, catalog);
        var normalized = QueryNormalizer.Normalize(bound.Root, bound.ColRefs, catalog);

        Assert.Equal(empty, LogicalPropertyDeriver.Derive(normalized, bound.ColRefs).MaxCardinality == 0L);
    }

    private static ScalarOp Predicate(RelOp op) => op switch
    {
        RelSelect select => select.Predicate,
        RelProject project => Predicate(project.Child),
        _ => throw new InvalidOperationException(op.GetType().Name),
    };
}
