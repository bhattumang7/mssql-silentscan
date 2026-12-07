using System.Xml.Linq;
using SilentScan.Core.Predicates;
using SilentScan.Tests.Support;
using SilentScan.Verify;

namespace SilentScan.Tests.Predicates;

[Trait("Category", "Oracle")]
[Trait("Rule", FindingRuleIds.Tier1FunctionWrappedColumnRuleId)]
public abstract class IndexedViewNoExpandEngineAgreementTests : OracleTestFixture
{
    private sealed record Case(string Name, string Predicate, bool Seeks, bool Flagged);

    private static readonly Case[] Cases =
    [
        new("BareKey", "K = 15", true, false),
        new("WrappedKey", "ABS(K) = 15", false, true),
        new("ArithmeticKey", "K + 0 = 15", false, true),
        new("BareSecondIndexColumn", "Code = 'c15'", true, false),
        new("WrappedSecondIndexColumn", "UPPER(Code) = 'C15'", false, true),
        new("ConvertedSecondIndexColumn", "Code = N'c15'", false, true),
        new("LeadingWildcard", "Code LIKE '%15'", false, true),
        new("WrappedColumnIndexedOnlyOnTheBaseTable", "ABS(V) = 3", false, false),
    ];

    protected override string Ddl => FullDdl;

    private static string FullDdl =>
        """
        SET ANSI_NULLS, QUOTED_IDENTIFIER, ANSI_PADDING, ANSI_WARNINGS, ARITHABORT, CONCAT_NULL_YIELDS_NULL ON;
        SET NUMERIC_ROUNDABORT OFF;
        GO
        CREATE TABLE dbo.T (K INT NOT NULL PRIMARY KEY, Code VARCHAR(20) COLLATE SQL_Latin1_General_CP1_CI_AS NOT NULL, V INT NOT NULL);
        GO
        WITH n AS (SELECT TOP (20000) ROW_NUMBER() OVER (ORDER BY (SELECT NULL)) AS r FROM sys.all_objects a CROSS JOIN sys.all_objects b)
        INSERT INTO dbo.T (K, Code, V) SELECT r, CONCAT('c', r), r % 7 FROM n;
        CREATE INDEX IX_T_V ON dbo.T (V);
        GO
        CREATE VIEW dbo.IV WITH SCHEMABINDING AS SELECT K, Code, V FROM dbo.T;
        GO
        CREATE UNIQUE CLUSTERED INDEX CX_IV ON dbo.IV (K);
        CREATE NONCLUSTERED INDEX IX_IV_Code ON dbo.IV (Code);
        GO
        """
        + "\n" + string.Concat(Cases.Select(c =>
            $"CREATE PROCEDURE dbo.P_{c.Name} AS SELECT K FROM dbo.IV WITH (NOEXPAND) WHERE {c.Predicate};\nGO\n"));

    public static TheoryData<string> CaseNames() => [.. Cases.Select(c => c.Name)];

    [Theory]
    [MemberData(nameof(CaseNames))]
    public async Task ScannerFlagsAPredicateOnAnUnexpandedIndexedViewExactlyWhereTheEngineLosesTheSeek(string name)
    {
        var match = Cases.Single(c => c.Name == name);
        var plan = XDocument.Parse(await CaptureActualPlanAsync($"EXEC dbo.P_{name};"));
        Assert.Equal(match.Seeks, SeeksTheView(plan));

        var report = await EngineAuthoritativeScan.ScanOnAsync(FullDdl, Options, null);
        var flagged = report.FindingsByRuleId.Values.SelectMany(findings => findings)
            .Any(f => f.Location.SourcePath == $"dbo.P_{name}");

        Assert.Equal(match.Flagged, flagged);
    }

    private static bool SeeksTheView(XDocument plan) =>
        plan.Descendants(ShowPlan.Ns + "RelOp")
            .SelectMany(op => op.Elements())
            .Any(access => access.Elements(ShowPlan.Ns + "SeekPredicates").Any()
                && access.Elements(ShowPlan.Ns + "Object").Any(o => ((string?)o.Attribute("Table"))?.Trim('[', ']') == "IV"));
}

public sealed class IndexedViewNoExpandOnDockerTests : IndexedViewNoExpandEngineAgreementTests
{
}

public sealed class IndexedViewNoExpandOnLatestTests : IndexedViewNoExpandEngineAgreementTests
{
    protected override SqlServerOptions Options => SqlServerOptions.LocalDockerLatest;
}
