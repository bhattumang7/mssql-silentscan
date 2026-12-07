using System.Globalization;
using System.Xml.Linq;
using SilentScan.Core.Predicates;
using SilentScan.Tests.Support;
using SilentScan.Verify;

namespace SilentScan.Tests.Predicates;

[Trait("Category", "Oracle")]
[Trait("Rule", FindingRuleIds.Tier1PartitionedViewMemberEliminationLostRuleId)]
public abstract class PartitionedViewMemberEliminationLostEngineAgreementTests : OracleTestFixture
{
    private sealed record Case(string Name, string View, string Predicate, int ExecutedMembers, bool Flagged);

    private static readonly Case[] Cases =
    [
        new("BareLiteral", "PV", "K = 15", 1, false),
        new("BareVariable", "PV", "K = @v", 1, false),
        new("BareRange", "PV", "K >= 12 AND K < 18", 1, false),
        new("BareBetweenAcrossMembers", "PV", "K BETWEEN 8 AND 12", 2, false),
        new("WrappedLiteral", "PV", "ABS(K) = 15", 4, true),
        new("WrappedVariable", "PV", "ABS(K) = @v", 4, true),
        new("ArithmeticRange", "PV", "K + 0 BETWEEN 12 AND 18", 4, true),
        new("WrappedInList", "PV", "ABS(K) IN (5, 25)", 4, true),
        new("WrappedBoundaryFromAbove", "PV", "ABS(K) > 35", 4, true),
        new("CastToSameType", "PV", "CAST(K AS INT) = 15", 4, false),
        new("CastWidening", "PV", "CAST(K AS BIGINT) = 15", 4, true),
        new("BareBesideWrapper", "PV", "ABS(K) = 15 AND K = 15", 1, false),
        new("WrapperWithinEveryMemberConstraint", "PV", "ABS(K) < 100", 4, false),
        new("WrapperNotEqual", "PV", "ABS(K) <> 15", 4, false),
        new("WrapperAgainstColumn", "PV", "ABS(K) = V", 4, false),
        new("WrapperUnderOr", "PV", "ABS(K) = 15 OR ABS(K) = 25", 4, false),
        new("BareUnderOr", "PV", "K = 15 OR K = 25", 2, false),
        new("BareBigintVariable", "PV", "K = @b", 1, false),
        new("UnconstrainedMembers", "UV", "ABS(K) = 15", 2, false),
        new("UnconstrainedMembersBare", "UV", "K = 15", 2, false),
        new("MixedMembersWrapped", "MV", "ABS(K) = 15", 2, true),
        new("MixedMembersBare", "MV", "K = 15", 1, false),
        new("DistinctUnionWrapped", "DV", "ABS(K) = 15", 2, false),
        new("ConstantJoinedMembersWrapped", "CV", "ABS(K) = 15", 4, true),
        new("ConstantJoinedMembersBare", "CV", "K = 15", 1, false),
        new("ConstantJoinedOuterWrapped", "PV CROSS JOIN (SELECT 1 AS J) AS j", "ABS(K) = 15", 4, true),
    ];

    protected override string Ddl => FullDdl;

    private static string FullDdl =>
        """
        CREATE TABLE dbo.M0 (K INT NOT NULL CHECK (K BETWEEN 0 AND 9), V INT NOT NULL, Pad CHAR(200) NOT NULL DEFAULT 'x');
        CREATE TABLE dbo.M1 (K INT NOT NULL CHECK (K BETWEEN 10 AND 19), V INT NOT NULL, Pad CHAR(200) NOT NULL DEFAULT 'x');
        CREATE TABLE dbo.M2 (K INT NOT NULL CHECK (K BETWEEN 20 AND 29), V INT NOT NULL, Pad CHAR(200) NOT NULL DEFAULT 'x');
        CREATE TABLE dbo.M3 (K INT NOT NULL CHECK (K BETWEEN 30 AND 39), V INT NOT NULL, Pad CHAR(200) NOT NULL DEFAULT 'x');
        CREATE TABLE dbo.N0 (K INT NOT NULL, V INT NOT NULL, Pad CHAR(200) NOT NULL DEFAULT 'x');
        CREATE TABLE dbo.N1 (K INT NOT NULL, V INT NOT NULL, Pad CHAR(200) NOT NULL DEFAULT 'x');
        CREATE CLUSTERED INDEX CX_M0 ON dbo.M0 (K);
        CREATE CLUSTERED INDEX CX_M1 ON dbo.M1 (K);
        CREATE CLUSTERED INDEX CX_M2 ON dbo.M2 (K);
        CREATE CLUSTERED INDEX CX_M3 ON dbo.M3 (K);
        GO
        CREATE VIEW dbo.PV AS SELECT K, V FROM dbo.M0 UNION ALL SELECT K, V FROM dbo.M1 UNION ALL SELECT K, V FROM dbo.M2 UNION ALL SELECT K, V FROM dbo.M3;
        GO
        CREATE VIEW dbo.UV AS SELECT K, V FROM dbo.N0 UNION ALL SELECT K, V FROM dbo.N1;
        GO
        CREATE VIEW dbo.MV AS SELECT K, V FROM dbo.M0 UNION ALL SELECT K, V FROM dbo.N1;
        GO
        CREATE VIEW dbo.DV AS SELECT K, V FROM dbo.M0 UNION SELECT K, V FROM dbo.M1;
        GO
        CREATE VIEW dbo.CV AS
        SELECT K, V FROM dbo.M0 CROSS JOIN (SELECT 1 AS J) AS j
        UNION ALL
        SELECT K, V FROM dbo.M1 CROSS JOIN (SELECT 1 AS J) AS j
        UNION ALL
        SELECT K, V FROM dbo.M2 CROSS JOIN (SELECT 1 AS J) AS j
        UNION ALL
        SELECT K, V FROM dbo.M3 CROSS JOIN (SELECT 1 AS J) AS j;
        GO
        WITH n AS (SELECT TOP (4000) ROW_NUMBER() OVER (ORDER BY (SELECT NULL)) AS r FROM sys.all_objects a CROSS JOIN sys.all_objects b)
        INSERT INTO dbo.M0 (K, V) SELECT r % 10, r % 7 FROM n;
        INSERT INTO dbo.M1 (K, V) SELECT 10 + K, V FROM dbo.M0;
        INSERT INTO dbo.M2 (K, V) SELECT 20 + K, V FROM dbo.M0;
        INSERT INTO dbo.M3 (K, V) SELECT 30 + K, V FROM dbo.M0;
        INSERT INTO dbo.N0 (K, V) SELECT K, V FROM dbo.M0;
        INSERT INTO dbo.N1 (K, V) SELECT 10 + K, V FROM dbo.M0;
        GO
        """
        + "\n" + string.Concat(Cases.Select(c =>
            $"CREATE PROCEDURE dbo.P_{c.Name} @v INT = 15, @b BIGINT = 15 AS SELECT V FROM dbo.{c.View} WHERE {c.Predicate};\nGO\n"));

    public static TheoryData<string> CaseNames() => [.. Cases.Select(c => c.Name)];

    [Theory]
    [MemberData(nameof(CaseNames))]
    public async Task ScannerFlagsAWrappedViewColumnExactlyWhereTheEngineReadsEveryMember(string name)
    {
        var match = Cases.Single(c => c.Name == name);
        var plan = XDocument.Parse(await CaptureActualPlanAsync($"EXEC dbo.P_{name};"));
        Assert.Equal(match.ExecutedMembers, ExecutedMembers(plan));

        var report = await EngineAuthoritativeScan.ScanOnAsync(FullDdl, Options, null);
        var flagged = report.FindingsByRuleId.Values.SelectMany(findings => findings).OfType<SargabilityFinding>()
            .Any(f => f.Kind == SargabilityFindingKind.PartitionedViewMemberEliminationLost && f.SourcePath == $"dbo.P_{name}");

        Assert.Equal(match.Flagged, flagged);
    }

    private static int ExecutedMembers(XDocument plan) =>
        plan.Descendants(ShowPlan.Ns + "RelOp")
            .SelectMany(op => op.Elements().SelectMany(e => e.Elements(ShowPlan.Ns + "Object"))
                .Where(o => ((string?)o.Attribute("Table"))?.Trim('[', ']') is { } table && table.Length == 2 && (table[0] is 'M' or 'N'))
                .Select(o => (Table: ((string)o.Attribute("Table")!).Trim('[', ']'), Operator: op)))
            .Where(read => read.Operator.Elements(ShowPlan.Ns + "RunTimeInformation").Descendants(ShowPlan.Ns + "RunTimeCountersPerThread")
                .Sum(counter => int.Parse((string?)counter.Attribute("ActualExecutions") ?? "0", CultureInfo.InvariantCulture)) > 0)
            .Select(read => read.Table)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Count();
}

public sealed class PartitionedViewMemberEliminationLostOnDockerTests : PartitionedViewMemberEliminationLostEngineAgreementTests
{
}

public sealed class PartitionedViewMemberEliminationLostOnLatestTests : PartitionedViewMemberEliminationLostEngineAgreementTests
{
    protected override SqlServerOptions Options => SqlServerOptions.LocalDockerLatest;
}
