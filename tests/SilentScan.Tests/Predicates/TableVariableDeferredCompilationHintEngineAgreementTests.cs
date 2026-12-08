using System.Xml.Linq;
using Microsoft.Data.SqlClient;
using SilentScan.Core.Predicates;
using SilentScan.Tests.Support;

namespace SilentScan.Tests.Predicates;

public sealed record DeferredHintCase(string Name, string Hints, bool Loop, bool Deferred, bool JoinsTemp = false)
{
    public string Procedure => "Case_" + Name;

    private string Read => $"FROM @t t JOIN dbo.Big b ON b.Id = t.Id{(JoinsTemp ? " LEFT JOIN #x x ON x.Id = t.Id" : string.Empty)}{(Hints.Length == 0 ? string.Empty : $" OPTION (USE HINT({Hints}))")};";

    private string TempSetup => JoinsTemp ? "CREATE TABLE #x (Id INT); INSERT INTO #x SELECT TOP (10) Id FROM dbo.Big; " : string.Empty;

    private string TempGrowth => JoinsTemp ? "INSERT INTO #x SELECT TOP (2000) Id FROM dbo.Big; " : string.Empty;

    public string Body => TempSetup + (Loop
        ? "DECLARE @t TABLE (Id INT); DECLARE @i INT = 0; DECLARE @c INT; INSERT INTO @t SELECT TOP (100) Id FROM dbo.Big; "
            + $"WHILE @i < 3 BEGIN SELECT @c = COUNT(*) {Read} INSERT INTO @t SELECT TOP (1000) Id FROM dbo.Big; {TempGrowth}SET @i = @i + 1; END"
        : $"DECLARE @t TABLE (Id INT); INSERT INTO @t SELECT TOP (90) Id FROM dbo.Big; SELECT COUNT(*) {Read}");
}

public abstract class DeferredHintFixture : ScannedDatabaseFixture
{
    private const string Ddl = """
        CREATE TABLE dbo.Big (Id INT NOT NULL PRIMARY KEY);
        INSERT INTO dbo.Big (Id) SELECT TOP (5000) ROW_NUMBER() OVER (ORDER BY (SELECT NULL)) FROM sys.all_objects a CROSS JOIN sys.all_objects b;
        GO
        """;

    protected abstract string DatabaseSetting { get; }

    internal abstract IReadOnlyList<DeferredHintCase> Cases { get; }

    protected override string Script => DatabaseSetting + "\nGO\n" + Ddl + "\n"
        + string.Concat(Cases.Select(c => $"CREATE PROCEDURE dbo.{c.Procedure} AS BEGIN {c.Body} END\nGO\n"));

    internal async Task AssertAgreementAsync(string name)
    {
        var hintCase = Cases.Single(c => c.Name == name);
        Assert.Equal(2, Servers.Count);

        foreach (var server in Servers)
        {
            var reads = await ReadsOfTheTableVariableAsync(server, hintCase);
            var label = $"{name} on {server.Label}: estimates {string.Join(",", reads.Select(r => r.Estimate))} actual {string.Join(",", reads.Select(r => r.Actual))}";
            Assert.True(reads.Count == (hintCase.Loop ? 3 : 1), label);
            var expected = hintCase.Deferred ? (double)reads[0].Actual : 1d;
            Assert.True(
                hintCase.JoinsTemp ? reads.All(r => r.Estimate.Equals((double)r.Actual)) : reads.All(r => r.Estimate.Equals(expected)),
                $"{label}, expected every estimate to be {(hintCase.JoinsTemp ? "the actual row count" : expected)}.");
            Assert.True(reads.Zip(reads.Skip(1)).All(pair => pair.Second.Actual > pair.First.Actual), label);
            Assert.True(reads[0].Actual > 1, label);
        }

        foreach (var server in Servers)
        {
            AssertReported(server, hintCase, FindingRuleIds.QueryAntiPatternTableVariableLowCompatEstimateRuleId, QueryAntiPatternFindingKind.TableVariableLowCompatEstimate, !hintCase.Deferred && !hintCase.JoinsTemp);
            AssertReported(server, hintCase, FindingRuleIds.QueryAntiPatternTableVariableStaleEstimateInLoopRuleId, QueryAntiPatternFindingKind.TableVariableStaleEstimateInLoop, hintCase.Loop && hintCase.Deferred && !hintCase.JoinsTemp);
        }
    }

    private static void AssertReported(ScannedServer server, DeferredHintCase hintCase, string ruleId, QueryAntiPatternFindingKind kind, bool expected)
    {
        var findings = server.Report.FindingsByRuleId.Values.SelectMany(f => f).OfType<QueryAntiPatternFinding>()
            .Count(f => f.Kind == kind && NamesProcedure(f.SourcePath, hintCase.Procedure));
        Assert.True(expected == findings > 0, $"{hintCase.Name} on {server.Label}: {findings} {kind} finding(s), expected reported={expected}.");
        var published = PublishedLocations(server.Report, id => id == ruleId);
        Assert.Equal(expected, published.Any(p => NamesProcedure(p, hintCase.Procedure)));
    }

    private static async Task<IReadOnlyList<(double Estimate, long Actual)>> ReadsOfTheTableVariableAsync(ScannedServer server, DeferredHintCase hintCase)
    {
        await using var connection = server.Connect();
        await connection.OpenAsync();
        await using (var on = new SqlCommand("SET STATISTICS XML ON;", connection))
        {
            await on.ExecuteNonQueryAsync();
        }

        var reads = new List<(double Estimate, long Actual)>();
        await using var command = new SqlCommand($"EXEC dbo.{hintCase.Procedure};", connection) { CommandTimeout = 60 };
        await using var reader = await command.ExecuteReaderAsync();
        do
        {
            while (await reader.ReadAsync())
            {
                if (reader.GetValue(0) is string text && text.Contains("ShowPlanXML", StringComparison.Ordinal))
                {
                    reads.AddRange(XDocument.Parse(text).Descendants(ShowPlan.Ns + "StmtSimple")
                        .Where(statement => ((string)statement.Attribute("StatementText")!).Contains("JOIN dbo.Big", StringComparison.Ordinal))
                        .SelectMany(statement => statement.Descendants(ShowPlan.Ns + "RelOp"))
                        .Where(op => op.Elements().SelectMany(e => e.Elements(ShowPlan.Ns + "Object"))
                            .Any(o => (string?)o.Attribute("Table") == "[@t]"))
                        .Select(op => (ShowPlan.EstimatedRows(op), op.Elements(ShowPlan.Ns + "RunTimeInformation")
                            .Elements(ShowPlan.Ns + "RunTimeCountersPerThread")
                            .Sum(counter => (long)counter.Attribute("ActualRows")!))));
                }
            }
        }
        while (await reader.NextResultAsync());

        return reads;
    }
}

public sealed class DeferredHintCurrentLevelFixture : DeferredHintFixture
{
    private const string Level140 = "'QUERY_OPTIMIZER_COMPATIBILITY_LEVEL_140'";

    private const string Force = "'FORCE_DEFERRED_COMPILATION_TV'";

    private const string Disable = "'DISABLE_DEFERRED_COMPILATION_TV'";

    internal static readonly DeferredHintCase[] All =
    [
        new("Hinted140", Level140, false, false),
        new("Hinted140Forced", $"{Level140}, {Force}", false, true),
        new("ForcedThenHinted140", $"{Force}, {Level140}", false, true),
        new("Hinted100Forced", $"'QUERY_OPTIMIZER_COMPATIBILITY_LEVEL_100', {Force}", false, true),
        new("Hinted140ForcedLowerCase", $"{Level140}, 'force_deferred_compilation_tv'", false, true),
        new("Hinted140ForcedAndDisabled", $"{Level140}, {Force}, {Disable}", false, false),
        new("Hinted140DisabledThenForced", $"{Level140}, {Disable}, {Force}", false, false),
        new("ForcedAndDisabled", $"{Force}, {Disable}", false, false),
        new("Forced", Force, false, true),
        new("LoopHinted140", Level140, true, false),
        new("LoopHinted140Forced", $"{Level140}, {Force}", true, true),
        new("LoopHinted140ForcedAndDisabled", $"{Level140}, {Force}, {Disable}", true, false),
        new("LoopForced", Force, true, true),
        new("LoopForcedJoinsGrowingTemp", Force, true, true, true),
    ];

    protected override string DatabaseSetting => "SELECT 1;";

    internal override IReadOnlyList<DeferredHintCase> Cases => All;
}

public sealed class DeferredHintLowLevelFixture : DeferredHintFixture
{
    private const string Force = "'FORCE_DEFERRED_COMPILATION_TV'";

    private const string Disable = "'DISABLE_DEFERRED_COMPILATION_TV'";

    internal static readonly DeferredHintCase[] All =
    [
        new("Plain", string.Empty, false, false),
        new("Forced", Force, false, true),
        new("ForcedAndDisabled", $"{Force}, {Disable}", false, false),
        new("Hinted160", "'QUERY_OPTIMIZER_COMPATIBILITY_LEVEL_160'", false, true),
        new("LoopPlain", string.Empty, true, false),
        new("PlainJoinsTemp", string.Empty, false, false, true),
        new("LoopPlainJoinsGrowingTemp", string.Empty, true, false, true),
        new("LoopForced", Force, true, true),
    ];

    protected override string DatabaseSetting => "ALTER DATABASE CURRENT SET COMPATIBILITY_LEVEL = 140;";

    internal override IReadOnlyList<DeferredHintCase> Cases => All;
}

public sealed class DeferredHintSwitchedOffFixture : DeferredHintFixture
{
    private const string Force = "'FORCE_DEFERRED_COMPILATION_TV'";

    private const string Level140 = "'QUERY_OPTIMIZER_COMPATIBILITY_LEVEL_140'";

    internal static readonly DeferredHintCase[] All =
    [
        new("Plain", string.Empty, false, false),
        new("Forced", Force, false, false),
        new("Hinted140Forced", $"{Level140}, {Force}", false, false),
        new("LoopForced", Force, true, false),
    ];

    protected override string DatabaseSetting => "ALTER DATABASE SCOPED CONFIGURATION SET DEFERRED_COMPILATION_TV = OFF;";

    internal override IReadOnlyList<DeferredHintCase> Cases => All;
}

internal static class DeferredHintCaseNames
{
    public static TheoryData<string> Of(IEnumerable<DeferredHintCase> cases)
    {
        var data = new TheoryData<string>();
        foreach (var hintCase in cases)
        {
            data.Add(hintCase.Name);
        }

        return data;
    }
}

[Trait("Category", "Oracle")]
[Trait("Rule", FindingRuleIds.QueryAntiPatternTableVariableLowCompatEstimateRuleId)]
[Trait("Rule", FindingRuleIds.QueryAntiPatternTableVariableStaleEstimateInLoopRuleId)]
public sealed class DeferredHintCurrentLevelEngineAgreementTests(DeferredHintCurrentLevelFixture fixture) : IClassFixture<DeferredHintCurrentLevelFixture>
{
    public static TheoryData<string> CaseNames() => DeferredHintCaseNames.Of(DeferredHintCurrentLevelFixture.All);

    [Theory]
    [MemberData(nameof(CaseNames))]
    public Task ScannerFollowsTheEstimateThatTheEngineUsesForTheTableVariableOnBothServers(string name) => fixture.AssertAgreementAsync(name);
}

[Trait("Category", "Oracle")]
[Trait("Rule", FindingRuleIds.QueryAntiPatternTableVariableLowCompatEstimateRuleId)]
[Trait("Rule", FindingRuleIds.QueryAntiPatternTableVariableStaleEstimateInLoopRuleId)]
public sealed class DeferredHintLowLevelEngineAgreementTests(DeferredHintLowLevelFixture fixture) : IClassFixture<DeferredHintLowLevelFixture>
{
    public static TheoryData<string> CaseNames() => DeferredHintCaseNames.Of(DeferredHintLowLevelFixture.All);

    [Theory]
    [MemberData(nameof(CaseNames))]
    public Task ScannerFollowsTheEstimateThatTheEngineUsesInADatabaseBelowTheLevelOnBothServers(string name) => fixture.AssertAgreementAsync(name);
}

[Trait("Category", "Oracle")]
[Trait("Rule", FindingRuleIds.QueryAntiPatternTableVariableLowCompatEstimateRuleId)]
[Trait("Rule", FindingRuleIds.QueryAntiPatternTableVariableStaleEstimateInLoopRuleId)]
public sealed class DeferredHintSwitchedOffEngineAgreementTests(DeferredHintSwitchedOffFixture fixture) : IClassFixture<DeferredHintSwitchedOffFixture>
{
    public static TheoryData<string> CaseNames() => DeferredHintCaseNames.Of(DeferredHintSwitchedOffFixture.All);

    [Theory]
    [MemberData(nameof(CaseNames))]
    public Task ScannerFollowsTheEstimateThatTheEngineUsesWhereTheDatabaseSwitchesDeferredCompilationOffOnBothServers(string name) => fixture.AssertAgreementAsync(name);
}
