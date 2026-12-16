using Microsoft.SqlServer.TransactSql.ScriptDom;
using SilentScan.Core.Catalog;
using SilentScan.Core.Optimizer.Cardinality;
using SilentScan.Core.Optimizer.Cascades;
using SilentScan.Core.Optimizer.Costing;
using SilentScan.Core.Optimizer.Engine;
using SilentScan.Core.Optimizer.Engine.Costing;
using SilentScan.Core.Parsing;
using SilentScan.Core.Rules;
using SilentScan.Tests.Support;
using SilentScan.Verify;
using SilentScan.Verify.Catalog;

namespace SilentScan.Tests.Predicates;

[Trait("Category", "Oracle")]
[Trait("Rule", FindingRuleIds.UntrustedForeignKeyRuleId)]
public abstract class JoinEliminationOuterJoinShapeEngineAgreementTests : OracleTestFixture
{
    private sealed record Case(string Name, string Statement, string Right, bool JoinKept);

    private static readonly Case[] Cases =
    [
        new("LeftJoinOnUniqueKey", "SELECT c.Id FROM dbo.C AS c LEFT JOIN dbo.U AS u ON c.A = u.A OPTION (MAXDOP 1);", "U", false),
        new("LeftJoinOnCompositeKey", "SELECT c.Id FROM dbo.C AS c LEFT JOIN dbo.K AS k ON c.A = k.A AND c.B = k.B OPTION (MAXDOP 1);", "K", false),
        new("LeftJoinOnNonKey", "SELECT c.Id FROM dbo.C AS c LEFT JOIN dbo.N AS n ON c.A = n.A OPTION (MAXDOP 1);", "N", true),
        new("LeftJoinOnNonKeyUnderDistinct", "SELECT DISTINCT c.Id FROM dbo.C AS c LEFT JOIN dbo.N AS n ON c.A = n.A OPTION (MAXDOP 1);", "N", false),
        new("LeftJoinOnNonKeyUnderGroupBy", "SELECT c.A FROM dbo.C AS c LEFT JOIN dbo.N AS n ON c.A = n.A GROUP BY c.A OPTION (MAXDOP 1);", "N", false),
        new("LeftJoinOnNonKeyUnderMinMax", "SELECT c.A, MIN(c.B) AS M FROM dbo.C AS c LEFT JOIN dbo.N AS n ON c.A = n.A GROUP BY c.A OPTION (MAXDOP 1);", "N", false),
        new("LeftJoinOnNonKeyUnderScalarMax", "SELECT MAX(c.B) AS M FROM dbo.C AS c LEFT JOIN dbo.N AS n ON c.A = n.A OPTION (MAXDOP 1);", "N", false),
        new("LeftJoinOnNonKeyUnderMinAndCount", "SELECT c.A, MIN(c.B) AS M, COUNT(*) AS K FROM dbo.C AS c LEFT JOIN dbo.N AS n ON c.A = n.A GROUP BY c.A OPTION (MAXDOP 1);", "N", true),
        new("LeftJoinOnNonKeyUnderDistinctMin", "SELECT c.A, MIN(DISTINCT c.B) AS M FROM dbo.C AS c LEFT JOIN dbo.N AS n ON c.A = n.A GROUP BY c.A OPTION (MAXDOP 1);", "N", false),
        new("LeftJoinUnderDistinctWithNewId", "SELECT DISTINCT c.Id, NEWID() AS G FROM dbo.C AS c LEFT JOIN dbo.N AS n ON c.A = n.A OPTION (MAXDOP 1);", "N", true),
        new("LeftJoinUnderDistinctWithRand", "SELECT DISTINCT c.A, RAND() AS G FROM dbo.C AS c LEFT JOIN dbo.N AS n ON c.A = n.A OPTION (MAXDOP 1);", "N", false),
        new("LeftJoinUnderDistinctWithGetDate", "SELECT DISTINCT c.A, GETDATE() AS G FROM dbo.C AS c LEFT JOIN dbo.N AS n ON c.A = n.A OPTION (MAXDOP 1);", "N", false),
        new("LeftJoinUnderDistinctWithColumnPlusRand", "SELECT DISTINCT c.A + RAND() AS G FROM dbo.C AS c LEFT JOIN dbo.N AS n ON c.A = n.A OPTION (MAXDOP 1);", "N", false),
        new("LeftJoinUnderDistinctWithAbsOfRand", "SELECT DISTINCT c.A, ABS(RAND()) AS G FROM dbo.C AS c LEFT JOIN dbo.N AS n ON c.A = n.A OPTION (MAXDOP 1);", "N", false),
        new("LeftJoinUnderDistinctWithColumnPlusNewId", "SELECT DISTINCT CONVERT(VARCHAR(40), c.A) + CONVERT(VARCHAR(40), NEWID()) AS G FROM dbo.C AS c LEFT JOIN dbo.N AS n ON c.A = n.A OPTION (MAXDOP 1);", "N", true),
        new("LeftJoinUnderDistinctWithAbs", "SELECT DISTINCT ABS(c.B) AS G FROM dbo.C AS c LEFT JOIN dbo.N AS n ON c.A = n.A OPTION (MAXDOP 1);", "N", false),
        new("LeftJoinUnderGroupByWithNewId", "SELECT c.A, MAX(NEWID()) AS G FROM dbo.C AS c LEFT JOIN dbo.N AS n ON c.A = n.A GROUP BY c.A OPTION (MAXDOP 1);", "N", false),
        new("LeftJoinOnNonKeyUnderCount", "SELECT c.A, COUNT(*) AS M FROM dbo.C AS c LEFT JOIN dbo.N AS n ON c.A = n.A GROUP BY c.A OPTION (MAXDOP 1);", "N", true),
        new("LeftJoinOnNonKeyUnderSum", "SELECT c.A, SUM(c.B) AS M FROM dbo.C AS c LEFT JOIN dbo.N AS n ON c.A = n.A GROUP BY c.A OPTION (MAXDOP 1);", "N", true),
        new("LeftJoinWithExtraEqualityOnUniqueKey", "SELECT c.Id FROM dbo.C AS c LEFT JOIN dbo.U AS u ON c.A = u.A AND c.B = u.V OPTION (MAXDOP 1);", "U", false),
        new("LeftJoinWithConstantOnUniqueKey", "SELECT c.Id FROM dbo.C AS c LEFT JOIN dbo.U AS u ON c.A = u.A AND u.V = 1 OPTION (MAXDOP 1);", "U", false),
        new("OuterApplyTopOne", "SELECT c.Id FROM dbo.C AS c OUTER APPLY (SELECT TOP (1) n.V FROM dbo.N AS n WHERE n.A = c.A ORDER BY n.V) AS x OPTION (MAXDOP 1);", "N", false),
        new("OuterApplyOnUniqueKey", "SELECT c.Id FROM dbo.C AS c OUTER APPLY (SELECT u.V FROM dbo.U AS u WHERE u.A = c.A) AS x OPTION (MAXDOP 1);", "U", false),
        new("OuterApplyOnNonKey", "SELECT c.Id FROM dbo.C AS c OUTER APPLY (SELECT n.V FROM dbo.N AS n WHERE n.A = c.A) AS x OPTION (MAXDOP 1);", "N", true),
        new("OuterApplyOnNonKeyUnderDistinct", "SELECT DISTINCT c.Id FROM dbo.C AS c OUTER APPLY (SELECT n.V FROM dbo.N AS n WHERE n.A = c.A) AS x OPTION (MAXDOP 1);", "N", false),
        new("OuterApplyScalarAggregate", "SELECT c.Id FROM dbo.C AS c OUTER APPLY (SELECT MAX(n.V) AS V FROM dbo.N AS n WHERE n.A = c.A) AS x OPTION (MAXDOP 1);", "N", false),
        new("OuterApplyUsedColumn", "SELECT c.Id, x.V FROM dbo.C AS c OUTER APPLY (SELECT TOP (1) n.V FROM dbo.N AS n WHERE n.A = c.A ORDER BY n.V) AS x OPTION (MAXDOP 1);", "N", true),
        new("OuterApplyGroupByConstantColumn", "SELECT c.Id FROM dbo.C AS c OUTER APPLY (SELECT n.A FROM dbo.N AS n WHERE n.A = 5 GROUP BY n.A) AS x OPTION (MAXDOP 1);", "N", false),
        new("OuterApplyGroupByTwoConstantColumns", "SELECT c.Id FROM dbo.C AS c OUTER APPLY (SELECT n.A FROM dbo.N AS n WHERE n.A = 5 AND n.V = 7 GROUP BY n.A, n.V) AS x OPTION (MAXDOP 1);", "N", false),
        new("OuterApplyGroupByOneConstantColumn", "SELECT c.Id FROM dbo.C AS c OUTER APPLY (SELECT n.A FROM dbo.N AS n WHERE n.A = 5 GROUP BY n.A, n.V) AS x OPTION (MAXDOP 1);", "N", true),
        new("OuterApplyGroupByColumnFilteredOnAnother", "SELECT c.Id FROM dbo.C AS c OUTER APPLY (SELECT n.A FROM dbo.N AS n WHERE n.V = 5 GROUP BY n.A) AS x OPTION (MAXDOP 1);", "N", true),
        new("OuterApplyGroupByCorrelatedColumn", "SELECT c.Id FROM dbo.C AS c OUTER APPLY (SELECT n.A FROM dbo.N AS n WHERE n.A = c.A GROUP BY n.A) AS x OPTION (MAXDOP 1);", "N", false),
        new("OuterApplyGroupByConstantColumnWithCount", "SELECT c.Id FROM dbo.C AS c OUTER APPLY (SELECT n.A, COUNT(*) AS K FROM dbo.N AS n WHERE n.A = 5 GROUP BY n.A) AS x OPTION (MAXDOP 1);", "N", false),
        new("LeftJoinDerivedGroupByConstantColumn", "SELECT c.Id FROM dbo.C AS c LEFT JOIN (SELECT n.A FROM dbo.N AS n WHERE n.A = 5 GROUP BY n.A) AS x ON 1 = 1 OPTION (MAXDOP 1);", "N", false),
        new("CrossApplyTopOne", "SELECT c.Id FROM dbo.C AS c CROSS APPLY (SELECT TOP (1) n.V FROM dbo.N AS n WHERE n.A = c.A ORDER BY n.V) AS x OPTION (MAXDOP 1);", "N", true),
    ];

    protected override string Ddl =>
        """
        CREATE TABLE dbo.U (A INT NOT NULL CONSTRAINT PK_U PRIMARY KEY, V INT NOT NULL);
        GO
        CREATE TABLE dbo.K (A INT NOT NULL, B INT NOT NULL, V INT NOT NULL, CONSTRAINT PK_K PRIMARY KEY (A, B));
        GO
        CREATE TABLE dbo.N (Id INT NOT NULL CONSTRAINT PK_N PRIMARY KEY, A INT NOT NULL, V INT NOT NULL);
        GO
        CREATE TABLE dbo.C (Id INT NOT NULL CONSTRAINT PK_C PRIMARY KEY, A INT NOT NULL, B INT NOT NULL);
        GO
        INSERT INTO dbo.U (A, V) VALUES (1, 1);
        INSERT INTO dbo.K (A, B, V) VALUES (1, 1, 1);
        INSERT INTO dbo.N (Id, A, V) VALUES (1, 1, 1), (2, 1, 2);
        INSERT INTO dbo.C (Id, A, B) VALUES (1, 1, 1);
        """;

    public static TheoryData<string> CaseNames() => [.. Cases.Select(c => c.Name)];

    [Theory]
    [MemberData(nameof(CaseNames))]
    public async Task ModelKeepsTheRightSideAccessExactlyWhereTheEngineKeepsIt(string name)
    {
        var match = Cases.Single(c => c.Name == name);

        var plan = await PlanInSessionAsync(string.Empty, match.Statement);
        var engineReadsRight = plan.Descendants().Any(e => e.Name.LocalName == "Object" && (string?)e.Attribute("Table") == $"[{match.Right}]");

        var liveCatalog = await new LiveCatalogReader(Options.BuildConnectionString(DatabaseName)).ReadAsync();

        Assert.Equal(match.JoinKept, engineReadsRight);
        Assert.Equal(match.JoinKept, ModelReadsRight(liveCatalog, match.Statement, match.Right, match.JoinKept));
    }

    private static bool ModelReadsRight(DatabaseCatalog catalog, string sql, string right, bool expectedKept)
    {
        var parsed = SqlScriptParser.ParseText("oracle.sql", sql);
        Assert.False(parsed.HasErrors);
        var statement = Assert.IsType<SelectStatement>(((TSqlScript)parsed.Fragment!).Batches[0].Statements[0]);
        var result = CascadesEngine.Optimize(
            statement, catalog, CardinalityModelOptions.New(catalog.CompatibilityLevel ?? 170), CostModelContext.From(catalog, statementMaxDop: 1));
        Assert.True(result.Plan is not null, result.UnmodeledReason ?? string.Empty);
        Assert.True(Reads(result.Plan!, right) == expectedKept, Dump(result.Plan!));
        return expectedKept;
    }

    private static string Dump(PhysicalPlanNode node) =>
        node.Description + " [" + string.Join(", ", node.Children.Select(Dump)) + "]";

    private static bool Reads(PhysicalPlanNode node, string table) =>
        node.Description.Contains($"PK_{table})", StringComparison.Ordinal) || node.Children.Any(c => Reads(c, table));
}

public sealed class JoinEliminationOuterJoinShapeOnDockerTests : JoinEliminationOuterJoinShapeEngineAgreementTests
{
}

public sealed class JoinEliminationOuterJoinShapeOnLatestTests : JoinEliminationOuterJoinShapeEngineAgreementTests
{
    protected override SqlServerOptions Options => SqlServerOptions.LocalDockerLatest;
}
