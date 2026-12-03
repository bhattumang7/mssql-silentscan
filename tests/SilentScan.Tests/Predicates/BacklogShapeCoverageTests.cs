using System.Text.Json;
using SilentScan.Core.Reporting.Sarif;
using SilentScan.Tests.Support;

namespace SilentScan.Tests.Predicates;

[Trait("Category", "Oracle")]
public sealed class BacklogShapeCoverageTests
{
    private const string Tables = """
        CREATE TABLE dbo.T (Id INT NOT NULL PRIMARY KEY, A INT NULL, V VARCHAR(10) NULL, D DATETIME NULL, N DECIMAL(10,2) NULL, M MONEY NULL, F FLOAT NULL, B VARBINARY(8000) NULL, W NVARCHAR(100) NULL, S VARCHAR(5000) NULL);
        CREATE TABLE dbo.U (K INT NOT NULL, X INT NULL);
        CREATE INDEX IX_T_V ON dbo.T (V);
        CREATE INDEX IX_T_D ON dbo.T (D);
        CREATE UNIQUE INDEX IX_U ON dbo.U (K) WITH (IGNORE_DUP_KEY = ON);
        GO
        """;

    public static TheoryData<string, string, string> Shapes() => new()
    {
        { "datetime-floor", "SELECT CAST(CAST(D AS INT) AS DATETIME) FROM dbo.T;", "datetime-floor-by-integer-cast" },
        { "leading-concat-wildcard", "DECLARE @p VARCHAR(10) = 'x'; SELECT Id FROM dbo.T WHERE V LIKE '%' + @p;", "leading-wildcard-like" },
        { "convert-variable-style", "DECLARE @s INT = 112; SELECT Id FROM dbo.T WHERE CONVERT(VARCHAR(8), D, @s) = '20200101';", "cast-or-convert-on-column" },
        { "merge-insert-values-truncation", "SET ANSI_WARNINGS OFF; MERGE dbo.T AS t USING (SELECT 1 AS Id) AS s ON t.Id = s.Id WHEN NOT MATCHED THEN INSERT (Id, V) VALUES (s.Id, 'abcdefghijklmnop');", "length-truncation" },
        { "merge-insert-column-truncation", "SET ANSI_WARNINGS OFF; MERGE dbo.T AS t USING (SELECT Id, S FROM dbo.T) AS s ON t.Id = s.Id + 1 WHEN NOT MATCHED THEN INSERT (Id, V) VALUES (s.Id, s.S);", "length-truncation" },
        { "insert-select-truncation", "SET ANSI_WARNINGS OFF; INSERT dbo.T (Id, V) SELECT Id, S FROM dbo.T;", "length-truncation" },
        { "output-into-truncation", "SET ANSI_WARNINGS OFF; DECLARE @o TABLE (V VARCHAR(2)); UPDATE dbo.T SET A = 1 OUTPUT inserted.V INTO @o;", "length-truncation" },
        { "lag-default", "SELECT LAG(A, 1, 1.5) OVER (ORDER BY Id) FROM dbo.T;", "lag-lead-default-converted" },
        { "varchar-nvarchar-merge", "SELECT CASE WHEN A = 1 THEN S ELSE W END FROM dbo.T;", "branch-type-merge" },
        { "ignore-dup-select", "INSERT INTO dbo.U (K) SELECT A FROM dbo.T;", "ignore-dup-key" },
        { "radians-int", "SELECT RADIANS(A) FROM dbo.T;", "radians" },
        { "dynamic-set", "EXEC sp_executesql N'SET NOCOUNT ON';", "dynamic-set" },
        { "update-from-many", "UPDATE t SET A = s.A FROM dbo.T AS t JOIN dbo.T AS s ON s.V = t.V;", "nonunique-update" },
        { "choose-random", "SELECT CHOOSE(ABS(CHECKSUM(NEWID())) % 3 + 1, 'a', 'b', 'c') FROM dbo.T;", "choose" },
        { "cte-twice", "WITH c AS (SELECT NEWID() AS g) SELECT 1 FROM c AS a JOIN c AS b ON a.g = b.g;", "multi-referenced-cte" },
    };

    [Theory]
    [MemberData(nameof(Shapes))]
    public async Task ShapeCompilesOnTheEngineAndIsReportedUnderTheExpectedRule(string name, string sql, string ruleFragment)
    {
        var report = await EngineAuthoritativeScan.ScanAsync(Tables + "\n" + sql);
        using var document = JsonDocument.Parse(SarifReportWriter.Write(report));
        var ruleIds = document.RootElement.GetProperty("runs")[0].GetProperty("results").EnumerateArray()
            .Select(result => result.GetProperty("ruleId").GetString()!).Distinct().OrderBy(id => id, StringComparer.Ordinal).ToList();
        Assert.True(
            ruleIds.Any(id => id.Contains(ruleFragment, StringComparison.Ordinal)),
            $"{name}: expected '{ruleFragment}', got [{string.Join(", ", ruleIds)}]");
    }
}
