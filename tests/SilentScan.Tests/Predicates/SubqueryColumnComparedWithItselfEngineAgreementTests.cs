using SilentScan.Core.Predicates;
using SilentScan.Tests.Support;

namespace SilentScan.Tests.Predicates;

[Trait("Category", "Oracle")]
public sealed class SubqueryColumnComparedWithItselfEngineAgreementTests : OracleTestFixture
{
    private const string RuleId = "silentscan/correctness/subquery-column-compared-with-itself";

    private sealed record SelfCase(string Name, string Query, string Intended, bool Flagged);

    private static readonly SelfCase[] Cases =
    [
        new("ExistsQualifiedInnerAndBare", "SELECT o.V FROM dbo.Parent AS o WHERE EXISTS (SELECT 1 FROM dbo.Child AS c WHERE c.Id = Id)", "SELECT o.V FROM dbo.Parent AS o WHERE EXISTS (SELECT 1 FROM dbo.Child AS c WHERE c.Id = o.Id)", true),
        new("ExistsBareThenQualifiedInner", "SELECT o.V FROM dbo.Parent AS o WHERE EXISTS (SELECT 1 FROM dbo.Child AS c WHERE Id = c.Id)", "SELECT o.V FROM dbo.Parent AS o WHERE EXISTS (SELECT 1 FROM dbo.Child AS c WHERE o.Id = c.Id)", true),
        new("ExistsTableNameQualifier", "SELECT o.V FROM dbo.Parent AS o WHERE EXISTS (SELECT 1 FROM dbo.Child WHERE Child.Id = Id)", "SELECT o.V FROM dbo.Parent AS o WHERE EXISTS (SELECT 1 FROM dbo.Child WHERE Child.Id = o.Id)", true),
        new("NotExists", "SELECT o.V FROM dbo.Parent AS o WHERE NOT EXISTS (SELECT 1 FROM dbo.Child AS c WHERE c.Id = Id)", "SELECT o.V FROM dbo.Parent AS o WHERE NOT EXISTS (SELECT 1 FROM dbo.Child AS c WHERE c.Id = o.Id)", true),
        new("InSubquery", "SELECT o.V FROM dbo.Parent AS o WHERE o.V IN (SELECT c.W FROM dbo.Child AS c WHERE c.Id = Id)", "SELECT o.V FROM dbo.Parent AS o WHERE o.V IN (SELECT c.W FROM dbo.Child AS c WHERE c.Id = o.Id)", true),
        new("ScalarSubquery", "SELECT o.V, (SELECT MAX(c.W) FROM dbo.Child AS c WHERE c.Id = Id) AS M FROM dbo.Parent AS o", "SELECT o.V, (SELECT MAX(c.W) FROM dbo.Child AS c WHERE c.Id = o.Id) AS M FROM dbo.Parent AS o", true),
        new("CrossApplyDerivedTable", "SELECT o.V, x.W FROM dbo.Parent AS o CROSS APPLY (SELECT TOP (1) c.W FROM dbo.Child AS c WHERE c.Id = Id ORDER BY c.W) AS x", "SELECT o.V, x.W FROM dbo.Parent AS o CROSS APPLY (SELECT TOP (1) c.W FROM dbo.Child AS c WHERE c.Id = o.Id ORDER BY c.W) AS x", true),
        new("NotEqualOperator", "SELECT o.V FROM dbo.Parent AS o WHERE EXISTS (SELECT 1 FROM dbo.Child AS c WHERE c.Id <> Id)", "SELECT o.V FROM dbo.Parent AS o WHERE EXISTS (SELECT 1 FROM dbo.Child AS c WHERE c.Id <> o.Id)", true),
        new("LessThanOperator", "SELECT o.V FROM dbo.Parent AS o WHERE EXISTS (SELECT 1 FROM dbo.Child AS c WHERE c.Id < Id)", "SELECT o.V FROM dbo.Parent AS o WHERE EXISTS (SELECT 1 FROM dbo.Child AS c WHERE c.Id < o.Id)", true),
        new("GreaterOrEqualOperator", "SELECT o.V FROM dbo.Parent AS o WHERE EXISTS (SELECT 1 FROM dbo.Child AS c WHERE c.Id >= Id)", "SELECT o.V FROM dbo.Parent AS o WHERE EXISTS (SELECT 1 FROM dbo.Child AS c WHERE c.Id >= o.Id)", true),
        new("OuterQualifiedCorrelation", "SELECT o.V FROM dbo.Parent AS o WHERE EXISTS (SELECT 1 FROM dbo.Child AS c WHERE c.Id = o.Id)", "SELECT o.V FROM dbo.Parent AS o WHERE EXISTS (SELECT 1 FROM dbo.Child AS c WHERE c.Id = o.Id)", false),
        new("OuterQualifiedBareInnerOnTheRight", "SELECT o.V FROM dbo.Parent AS o WHERE EXISTS (SELECT 1 FROM dbo.Child AS c WHERE o.Id = Id)", "SELECT o.V FROM dbo.Parent AS o WHERE EXISTS (SELECT 1 FROM dbo.Child AS c WHERE o.Id = c.Id)", false),
        new("InnerColumnWithAnotherName", "SELECT o.V FROM dbo.Parent AS o WHERE EXISTS (SELECT 1 FROM dbo.Child AS c WHERE c.ParentId = Id)", "SELECT o.V FROM dbo.Parent AS o WHERE EXISTS (SELECT 1 FROM dbo.Child AS c WHERE c.ParentId = o.Id)", false),
        new("EnclosingQueryLacksTheName", "SELECT o.V FROM dbo.Parent AS o WHERE EXISTS (SELECT 1 FROM dbo.Child AS c WHERE c.W = W)", "SELECT o.V FROM dbo.Parent AS o WHERE EXISTS (SELECT 1 FROM dbo.Child AS c WHERE c.W = W)", false),
        new("NoSubquery", "SELECT c.W FROM dbo.Child AS c WHERE c.Id = Id", "SELECT c.W FROM dbo.Child AS c WHERE c.Id = c.Id", false),
        new("BothOperandsBare", "SELECT o.V FROM dbo.Parent AS o WHERE EXISTS (SELECT 1 FROM dbo.Child AS c WHERE Id = Id)", "SELECT o.V FROM dbo.Parent AS o WHERE EXISTS (SELECT 1 FROM dbo.Child AS c WHERE Id = Id)", false),
        new("SelfJoinedInnerSources", "SELECT o.V FROM dbo.Parent AS o WHERE EXISTS (SELECT 1 FROM dbo.Child AS c JOIN dbo.Child AS d ON d.W = c.W WHERE c.Id = d.Id)", "SELECT o.V FROM dbo.Parent AS o WHERE EXISTS (SELECT 1 FROM dbo.Child AS c JOIN dbo.Child AS d ON d.W = c.W WHERE c.Id = d.Id)", false),
    ];

    private static readonly Lazy<Task<HashSet<string>>> FlaggedProcedures = new(FlaggedProceduresAsync);

    public static TheoryData<string> CaseNames() => [.. Cases.Select(c => c.Name)];

    protected override string Ddl => FullDdl;

    private static string FullDdl => SchemaDdl + string.Concat(Cases.Select(ProcedureDdl));

    private static string SchemaDdl => """
        CREATE TABLE dbo.Parent (Id INT NOT NULL, V INT NOT NULL);
        CREATE TABLE dbo.Child (Id INT NOT NULL, ParentId INT NOT NULL, W INT NOT NULL);
        GO
        INSERT INTO dbo.Parent (Id, V) VALUES (1, 8), (2, 20), (3, 7), (4, 40);
        INSERT INTO dbo.Child (Id, ParentId, W) VALUES (2, 2, 7), (3, 3, 8);
        GO

        """;

    private static string ProcedureDdl(SelfCase c) =>
        $"CREATE PROCEDURE dbo.P_{c.Name} AS BEGIN\n{c.Query};\nEND;\nGO\n";

    private static async Task<HashSet<string>> FlaggedProceduresAsync()
    {
        var report = await EngineAuthoritativeScan.ScanAsync(FullDdl);
        return [.. report.FindingsByRuleId.Values.SelectMany(findings => findings).OfType<ControlFlowRiskFinding>().Where(f => f.RuleId == RuleId).Select(f => f.ModuleQualifiedName)];
    }

    private static string Canonical(IEnumerable<object?[]> rows) =>
        string.Join("|", rows.Select(row => string.Join(",", row.Select(cell => Convert.ToString(cell, System.Globalization.CultureInfo.InvariantCulture)))).OrderBy(line => line, StringComparer.Ordinal));

    [Theory]
    [MemberData(nameof(CaseNames))]
    public async Task ScannerReportsTheComparisonExactlyWhereTheEngineComparesTheInnerColumnWithItself(string name)
    {
        var match = Cases.Single(c => c.Name == name);

        var asWritten = Canonical(await RowsAsync($"EXEC dbo.P_{name};"));
        var asIntended = Canonical(await RowsAsync(match.Intended));
        var flagged = (await FlaggedProcedures.Value).Contains($"dbo.P_{name}");

        Assert.Equal(match.Flagged, flagged);
        if (match.Flagged)
        {
            Assert.NotEqual(asIntended, asWritten);
        }
    }
}
