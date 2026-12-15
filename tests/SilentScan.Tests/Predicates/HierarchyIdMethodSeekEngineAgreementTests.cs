using SilentScan.Core.Predicates;
using SilentScan.Tests.Support;

namespace SilentScan.Tests.Predicates;

[Trait("Category", "Oracle")]
[Trait("Rule", FindingRuleIds.Tier1FunctionWrappedColumnRuleId)]
public sealed class HierarchyIdMethodSeekEngineAgreementTests : OracleTestFixture
{
    private const int NoPlanBecauseOfHints = 8622;

    private sealed record MethodCase(string Name, string Predicate, bool Seekable);

    private static readonly MethodCase[] Cases =
    [
        new("Ancestor_One", "H.GetAncestor(1) = @x", true),
        new("Ancestor_Two", "H.GetAncestor(2) = @x", true),
        new("Ancestor_Swapped", "@x = H.GetAncestor(1)", true),
        new("IsDescendantOf", "H.IsDescendantOf(@x) = 1", true),
        new("Level", "H.GetLevel() = 1", false),
        new("ToStringEquality", "H.ToString() = '/1/'", false),
    ];

    private static readonly Lazy<Task<HashSet<string>>> FlaggedProcedures = new(FlaggedProceduresAsync);

    public static TheoryData<string> CaseNames() => [.. Cases.Select(c => c.Name)];

    protected override string Ddl => FullDdl;

    private static string FullDdl =>
        """
        CREATE TABLE dbo.Tree (Id INT NOT NULL PRIMARY KEY, H HIERARCHYID NOT NULL);
        GO
        CREATE INDEX IX_Tree_H ON dbo.Tree (H);
        GO

        """
        + string.Concat(Cases.Select(ProcedureDdl));

    private static string ProcedureDdl(MethodCase c) =>
        $"CREATE PROCEDURE dbo.{c.Name} @x HIERARCHYID = '/1/' AS SELECT Id FROM dbo.Tree WITH (FORCESEEK) WHERE {c.Predicate};\nGO\n";

    private static async Task<HashSet<string>> FlaggedProceduresAsync()
    {
        var report = await EngineAuthoritativeScan.ScanAsync(FullDdl);
        return [.. report.FindingsByRuleId.Values.SelectMany(findings => findings).OfType<SargabilityFinding>().Select(f => f.SourcePath)];
    }

    [Theory]
    [MemberData(nameof(CaseNames))]
    public async Task ScannerIsSilentOnAMethodCallTheEngineRewritesToASeekRange(string name)
    {
        var match = Cases.Single(c => c.Name == name);

        var engineError = await SqlErrorNumberAsync($"EXEC dbo.{name};");
        var flagged = (await FlaggedProcedures.Value).Contains($"dbo.{name}");

        Assert.Equal(match.Seekable ? null : NoPlanBecauseOfHints, engineError);
        Assert.True(!match.Seekable || !flagged, $"{match.Predicate} is rewritten to a seek by the engine but the scanner reports it");
    }
}
