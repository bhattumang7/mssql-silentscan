using SilentScan.Core.Catalog;
using SilentScan.Core.Lineage;
using SilentScan.Core.Parsing;
using SilentScan.Core.Predicates;
using SilentScan.Core.Rules;
using SilentScan.Tests.Support;

namespace SilentScan.Tests.Predicates;

[Trait("Category", "Oracle")]
[Trait("Rule", FindingRuleIds.ScalarUdfNestedUnderViewOrTvfRuleId)]
public sealed class ScalarUdfViewColumnOracleTests : OracleTestFixture
{
    private static readonly (string Name, string Body, bool HasC)[] Views =
    [
        ("vSelect", "SELECT Id, dbo.F(V) AS C FROM dbo.T", true),
        ("vNested", "SELECT Id, C FROM dbo.vSelect", true),
        ("vNestedUnused", "SELECT Id FROM dbo.vSelect", false),
        ("vStar", "SELECT * FROM dbo.vSelect", true),
        ("vAliasStar", "SELECT s.* FROM dbo.vSelect AS s", true),
        ("vWhere", "SELECT Id FROM dbo.T WHERE dbo.F(V) > 0", false),
        ("vDistinctKey", "SELECT DISTINCT Id, dbo.F(V) AS C FROM dbo.T", true),
        ("vDistinct", "SELECT DISTINCT V AS Id, dbo.F(V) AS C FROM dbo.T", true),
        ("vUnion", "SELECT Id, dbo.F(V) AS C FROM dbo.T UNION SELECT Id, 0 FROM dbo.T", true),
        ("vUnionAll", "SELECT Id, dbo.F(V) AS C FROM dbo.T UNION ALL SELECT Id, 0 FROM dbo.T", true),
        ("vMax", "SELECT Id, MAX(dbo.F(V)) AS C FROM dbo.T GROUP BY Id", true),
        ("vGroupExpression", "SELECT dbo.F(V) AS C, COUNT(*) AS Id FROM dbo.T GROUP BY dbo.F(V)", true),
        ("vGroupColumn", "SELECT V AS Id, dbo.F(V) AS C FROM dbo.T GROUP BY V", true),
        ("vHaving", "SELECT V AS Id FROM dbo.T GROUP BY V HAVING MAX(dbo.F(V)) > 0", false),
        ("vDerived", "SELECT Id FROM (SELECT Id, dbo.F(V) AS C FROM dbo.T) AS d", false),
        ("vDerivedUsed", "SELECT Id, X AS C FROM (SELECT Id, dbo.F(V) AS X FROM dbo.T) AS d", true),
        ("vCte", "WITH c AS (SELECT Id, dbo.F(V) AS C FROM dbo.T) SELECT Id FROM c", false),
        ("vCteUsed", "WITH c AS (SELECT Id, dbo.F(V) AS C FROM dbo.T) SELECT Id, C FROM c", true),
        ("vTopOrder", "SELECT TOP (10) Id, dbo.F(V) AS C FROM dbo.T ORDER BY C", true),
        ("vJoinOn", "SELECT a.Id FROM dbo.T AS a JOIN dbo.T AS b ON a.Id = b.Id AND dbo.F(b.V) > 0", false),
        ("vJoinColumn", "SELECT a.Id, b.C FROM dbo.T AS a JOIN dbo.vSelect AS b ON a.Id = b.Id", true),
        ("vJoinUnused", "SELECT a.Id FROM dbo.T AS a JOIN dbo.vSelect AS b ON a.Id = b.Id", false),
        ("vOuterRemovable", "SELECT a.Id FROM dbo.T AS a LEFT JOIN dbo.T AS b ON b.Id = a.Id AND dbo.F(a.V) > 0", false),
        ("vOuterKept", "SELECT a.Id, b.V AS C FROM dbo.T AS a LEFT JOIN dbo.T AS b ON b.Id = a.Id AND dbo.F(a.V) > 0", true),
        ("vExists", "SELECT a.Id FROM dbo.T AS a WHERE EXISTS (SELECT dbo.F(b.V) FROM dbo.T AS b WHERE b.Id = a.Id)", false),
        ("vSubquery", "SELECT a.Id, (SELECT dbo.F(b.V) FROM dbo.T AS b WHERE b.Id = a.Id) AS C FROM dbo.T AS a", true),
        ("vApply", "SELECT a.Id, x.C FROM dbo.T AS a CROSS APPLY (SELECT dbo.F(a.V) AS C) AS x", true),
        ("vApplyUnused", "SELECT a.Id FROM dbo.T AS a CROSS APPLY (SELECT dbo.F(a.V) AS C) AS x", false),
        ("vOverDistinct", "SELECT Id, C FROM dbo.vDistinct", true),
        ("vComputedOverDistinct", "SELECT Id + 0 AS Id, C FROM dbo.vDistinct", true),
        ("vFilteredDistinct", "SELECT DISTINCT V AS Id, dbo.F(V) AS C FROM dbo.T WHERE V > 0", true),
        ("vFilterOverDistinct", "SELECT Id, C FROM dbo.vDistinct WHERE Id > 0", true),
        ("vDistinctComputed", "SELECT DISTINCT V + 0 AS Id, dbo.F(V) AS C FROM dbo.T", true),
        ("vGroupBare", "SELECT V AS Id, V AS C FROM dbo.T GROUP BY V, dbo.F(V)", true),
        ("vDistinctOverDistinct", "SELECT DISTINCT Id, C FROM dbo.vDistinct", true),
        ("vDistinctTopHundred", "SELECT TOP (100) PERCENT Id, C FROM dbo.vDistinct", true),
        ("vScalarAggregate", "SELECT MAX(Id) AS Id, MAX(dbo.F(V)) AS C FROM dbo.T", true),
        ("vNoFrom", "SELECT 1 AS Id, dbo.F(1) AS C", true),
        ("vAggregateBranch", "SELECT Id, dbo.F(V) AS C FROM dbo.T UNION ALL SELECT MAX(Id), 0 FROM dbo.T", true),
        ("vValues", "SELECT v.Id, dbo.F(v.Id) AS C FROM (VALUES (1), (2)) AS v(Id)", true),
        ("vFullJoinViews", "SELECT a.Id, b.C FROM dbo.vSelect AS a FULL JOIN dbo.vSelect AS b ON a.Id = b.Id", true),
        ("vCrossOneRow", "SELECT a.Id, b.C FROM (SELECT 1 AS Id) AS a CROSS JOIN (SELECT dbo.F(1) AS C) AS b", true),
        ("vApplyOneRow", "SELECT a.Id, b.C FROM (SELECT 1 AS Id) AS a CROSS APPLY (SELECT dbo.F(a.Id) AS C) AS b", true),
    ];

    private static readonly (string Query, bool NeedsC)[] Consumers =
    [
        ("SELECT Id FROM dbo.{0};", false),
        ("SELECT * FROM dbo.{0};", false),
        ("SELECT COUNT(*) FROM dbo.{0};", false),
        ("SELECT C FROM dbo.{0};", true),
        ("SELECT Id FROM dbo.{0} WHERE C > 0;", true),
        ("SELECT Id FROM dbo.{0} ORDER BY C;", true),
        ("SELECT v.Id FROM dbo.{0} AS v JOIN dbo.T AS t ON t.Id = v.Id;", false),
        ("SELECT d.Id FROM (SELECT * FROM dbo.{0}) AS d;", false),
        ("WITH c AS (SELECT * FROM dbo.{0}) SELECT Id FROM c;", false),
        ("SELECT Id FROM dbo.T AS t WHERE EXISTS (SELECT * FROM dbo.{0} AS v WHERE v.Id = t.Id);", false),
        ("SELECT Id FROM dbo.T AS t WHERE EXISTS (SELECT * FROM dbo.{0});", false),
        ("SELECT Id FROM dbo.T AS t WHERE NOT EXISTS (SELECT 1 FROM dbo.{0} AS v WHERE v.Id = t.Id);", false),
        ("SELECT Id FROM dbo.T AS t WHERE EXISTS (SELECT DISTINCT Id FROM dbo.{0});", false),
        ("SELECT Id FROM dbo.T AS t WHERE EXISTS (SELECT * FROM (SELECT * FROM dbo.{0}) AS d);", false),
        ("SELECT Id FROM dbo.T AS t WHERE EXISTS (SELECT * FROM dbo.{0} AS v JOIN dbo.T AS x ON x.Id = v.Id);", false),
        ("SELECT Id FROM dbo.T AS t WHERE EXISTS (SELECT MAX(Id) FROM dbo.{0});", false),
        ("SELECT Id FROM dbo.T AS t WHERE EXISTS (SELECT TOP (0) * FROM dbo.{0});", false),
        ("SELECT Id FROM dbo.T AS t WHERE EXISTS (SELECT TOP (1) * FROM dbo.{0});", false),
        ("SELECT Id FROM dbo.T AS t WHERE EXISTS (SELECT Id FROM dbo.{0} ORDER BY Id OFFSET 0 ROWS);", false),
        ("SELECT DISTINCT Id FROM dbo.{0};", false),
        ("SELECT Id FROM dbo.{0} GROUP BY Id;", false),
        (InSubquery, false),
        ("SELECT Id FROM dbo.T WHERE Id IN (SELECT Id FROM dbo.{0} WHERE Id > 0);", false),
        ("SELECT Id FROM dbo.T WHERE Id NOT IN (SELECT Id FROM dbo.{0});", false),
        ("SELECT Id FROM dbo.T WHERE Id = ANY (SELECT Id FROM dbo.{0});", false),
        ("SELECT Id FROM dbo.T WHERE Id > ALL (SELECT Id FROM dbo.{0});", false),
        ("SELECT Id FROM dbo.T WHERE Id IN (SELECT DISTINCT Id FROM dbo.{0});", false),
    ];

    private const string InSubquery = "SELECT Id FROM dbo.T WHERE Id IN (SELECT Id FROM dbo.{0});";

    protected override string Ddl => """
        CREATE TABLE dbo.T (Id INT NOT NULL PRIMARY KEY, V INT NOT NULL);
        GO
        INSERT INTO dbo.T (Id, V) SELECT TOP (20) ROW_NUMBER() OVER (ORDER BY (SELECT NULL)), ROW_NUMBER() OVER (ORDER BY (SELECT NULL)) FROM sys.all_objects;
        GO
        CREATE FUNCTION dbo.F(@x INT) RETURNS INT WITH INLINE = OFF AS BEGIN RETURN @x + 1; END;
        GO

        """ + string.Concat(Views.Select(v => $"CREATE VIEW dbo.{v.Name} AS {v.Body};\nGO\n"));

    [Fact]
    public async Task NestedFindingMatchesWhetherTheEngineRunsTheFunctionForEveryViewShapeAndConsumer()
    {
        const string counter = "SELECT ISNULL(SUM(execution_count), 0) FROM sys.dm_exec_function_stats WHERE database_id = DB_ID() AND object_id = OBJECT_ID('dbo.F');";
        var mismatches = new List<string>();
        foreach (var view in Views)
        {
            foreach (var consumer in Consumers.Where(c => view.HasC || !c.NeedsC))
            {
                var statement = string.Format(System.Globalization.CultureInfo.InvariantCulture, consumer.Query, view.Name);
                var before = await ScalarAsync<long>(counter);
                await ExecuteAsync(statement);
                var runs = await ScalarAsync<long>(counter) > before;
                if (Reports(statement) != runs)
                {
                    mismatches.Add($"{view.Name} | {statement} | engine runs: {runs}");
                }
            }
        }

        Assert.True(mismatches.Count == 0, string.Join(Environment.NewLine, mismatches));
    }

    private bool Reports(string statement)
    {
        var script = SqlScriptParser.ParseText("schema.sql", Ddl);
        var query = SqlScriptParser.ParseText("query.sql", statement);
        var catalog = CatalogBuilder.Build([script]);
        var (views, _) = ViewDefinitionExtractor.Extract([script], catalog.DefaultCollation, catalog.TypeAliases);
        return ScalarUdfScanner.Scan(query, catalog, ScalarUdfMap.Build(views, catalog))
            .Any(f => f.Kind == ScalarUdfFindingKind.NestedUnderViewOrTvf);
    }
}
