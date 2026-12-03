using System.Globalization;
using System.Xml.Linq;
using SilentScan.Core.Predicates;
using SilentScan.Tests.Support;
using SilentScan.Verify;

namespace SilentScan.Tests.Predicates;

[Trait("Category", "Oracle")]
[Trait("Rule", FindingRuleIds.Tier1PartitionEliminationLostRuleId)]
public abstract class PartitionEliminationLostEngineAgreementTests : OracleTestFixture
{
    private const int TotalPartitions = 4;

    private sealed record Case(string Name, string Table, string Predicate, bool Eliminates, bool Flagged, int? Accessed = null);

    private static readonly Case[] Cases =
    [
        new("BareEquality", "R", "K = 15", true, false, 1),
        new("BareRange", "R", "K >= 10 AND K < 20", true, false, 1),
        new("BareIn", "R", "K IN (5, 25)", true, false, 2),
        new("BareBetween", "R", "K BETWEEN 12 AND 18", true, false, 1),
        new("BareVariable", "R", "K = @p", true, false, 1),
        new("SafeOtherSideConversion", "R", "K = CAST(15 AS SMALLINT)", true, false, 1),
        new("RightBelowBoundary", "R", "K < 10", true, false, 1),
        new("RightAtBoundaryInclusive", "R", "K <= 10", true, false, 2),
        new("RightAboveBoundary", "R", "K > 10", true, false, 3),
        new("LeftAboveBoundary", "L", "K > 10", false, false, 4),
        new("LeftBelowBoundary", "L", "K < 10", true, false, 1),
        new("LeftAtBoundaryInclusive", "L", "K <= 10", true, false, 1),
        new("LeftAtBoundaryFromAbove", "L", "K >= 10", false, false, 4),
        new("BareNotEqual", "R", "K <> 15", false, false, 4),
        new("BareBesideWrapper", "R", "K = 15 AND ABS(K) > 0", true, false, 1),
        new("BareOrDifferentColumn", "R", "K = 15 OR V = 2", false, false, 4),
        new("DatetimeBareLiteral", "DT", "D >= '20200101' AND D < '20210101'", true, false, 1),
        new("DatetimeBareVariable", "DT", "D = @d", true, false, 1),
        new("ColumnAddedZero", "R", "K + 0 = 15", false, true, 4),
        new("ColumnMultipliedByOne", "R", "K * 1 BETWEEN 12 AND 18", false, true, 4),
        new("AbsoluteValue", "R", "ABS(K) = 15", false, true, 4),
        new("IsNullWrapperOnNotNull", "R", "ISNULL(K, 0) = 15", true, false, 1),
        new("IsNullWrapperOnNullable", "N", "ISNULL(K, 0) = 15", false, true, 4),
        new("CastToVarchar", "R", "CAST(K AS VARCHAR(10)) = '15'", false, true, 4),
        new("WrapperInList", "R", "ABS(K) IN (5, 25)", false, true, 4),
        new("WrapperOnLeftPartitioning", "L", "K + 0 > 10", false, true, 4),
        new("YearOfDatetime", "DT", "YEAR(D) = 2020", false, true, 4),
        new("DateAddOnDatetime", "DT", "DATEADD(DAY, 1, D) >= '20200101'", false, true, 4),
        new("ConvertToStyleText", "DT", "CONVERT(CHAR(8), D, 112) = '20200101'", false, true, 4),
        new("WrapperBesideOtherColumnFilter", "R", "ABS(K) = 15 AND V = 2", false, true, 4),
        new("WrapperOnNonPartitioningColumn", "R", "ABS(V) = 15 AND K = 15", true, false, 1),
        new("WrapperOnNonPartitioningColumnAlone", "R", "ABS(V) = 15", false, false, 4),
        new("WrapperUnderOr", "R", "ABS(K) = 15 OR ABS(K) = 25", false, false, 4),
        new("WrapperNotEqual", "R", "ABS(K) <> 15", false, false, 4),
        new("WrapperNegated", "R", "NOT (ABS(K) = 15)", false, false, 4),
        new("WrapperAgainstColumn", "R", "ABS(K) = V", false, false, 4),
        new("WrapperOnUnpartitionedTable", "U", "ABS(K) = 15", false, false),
        new("CastWideningNumeric", "R", "CAST(K AS BIGINT) = 15", false, true, 4),
        new("CastDatetimeToDate", "DT", "CAST(D AS DATE) = '20200101'", false, true, 4),
        new("CastToSameType", "R", "CAST(K AS INT) = 15", false, false, 4),
        new("GapColumnConvertedByBigintVariable", "R", "K = @b", false, false, 4),
        new("GapColumnConvertedByDecimalVariable", "R", "K = @n", false, false, 4),
        new("GapColumnConvertedByDatetime2Variable", "DT", "D = @d2", false, false, 4),
        new("VarcharVariableAgainstInt", "R", "K = @s", true, false, 1),
        new("VarcharVariableAgainstDatetime", "DT", "D = @sd", true, false, 1),
    ];

    protected override string Ddl => FullDdl;

    private static string FullDdl =>
        """
        CREATE PARTITION FUNCTION PfRight (INT) AS RANGE RIGHT FOR VALUES (10, 20, 30);
        GO
        CREATE PARTITION SCHEME PsRight AS PARTITION PfRight ALL TO ([PRIMARY]);
        GO
        CREATE PARTITION FUNCTION PfLeft (INT) AS RANGE LEFT FOR VALUES (10, 20, 30);
        GO
        CREATE PARTITION SCHEME PsLeft AS PARTITION PfLeft ALL TO ([PRIMARY]);
        GO
        CREATE PARTITION FUNCTION PfDate (DATETIME) AS RANGE RIGHT FOR VALUES ('20200101', '20210101', '20220101');
        GO
        CREATE PARTITION SCHEME PsDate AS PARTITION PfDate ALL TO ([PRIMARY]);
        GO
        CREATE TABLE dbo.R (K INT NOT NULL, V INT NOT NULL, Pad CHAR(200) NOT NULL DEFAULT 'x') ON PsRight (K);
        CREATE CLUSTERED INDEX CX_R ON dbo.R (K) ON PsRight (K);
        CREATE TABLE dbo.L (K INT NOT NULL, V INT NOT NULL, Pad CHAR(200) NOT NULL DEFAULT 'x') ON PsLeft (K);
        CREATE CLUSTERED INDEX CX_L ON dbo.L (K) ON PsLeft (K);
        CREATE TABLE dbo.N (K INT NULL, V INT NOT NULL, Pad CHAR(200) NOT NULL DEFAULT 'x') ON PsRight (K);
        CREATE CLUSTERED INDEX CX_N ON dbo.N (K) ON PsRight (K);
        CREATE TABLE dbo.DT (D DATETIME NOT NULL, V INT NOT NULL, Pad CHAR(200) NOT NULL DEFAULT 'x') ON PsDate (D);
        CREATE CLUSTERED INDEX CX_DT ON dbo.DT (D) ON PsDate (D);
        CREATE TABLE dbo.U (K INT NOT NULL, V INT NOT NULL, Pad CHAR(200) NOT NULL DEFAULT 'x');
        CREATE CLUSTERED INDEX CX_U ON dbo.U (K);
        GO
        INSERT INTO dbo.R (K, V) SELECT TOP (2000) ROW_NUMBER() OVER (ORDER BY (SELECT NULL)) % 40, ROW_NUMBER() OVER (ORDER BY (SELECT NULL)) % 7 FROM sys.all_objects a CROSS JOIN sys.all_objects b;
        INSERT INTO dbo.L (K, V) SELECT K, V FROM dbo.R;
        INSERT INTO dbo.N (K, V) SELECT K, V FROM dbo.R;
        INSERT INTO dbo.U (K, V) SELECT K, V FROM dbo.R;
        INSERT INTO dbo.DT (D, V) SELECT DATEADD(DAY, K * 36, '20190601'), V FROM dbo.R;
        GO
        """
        + "\n" + string.Concat(Cases.Select(c =>
            $"CREATE PROCEDURE dbo.P_{c.Name} @p INT = 15, @d DATETIME = '20200615', @b BIGINT = 15, @s VARCHAR(10) = '15', @n DECIMAL(9, 2) = 15, @d2 DATETIME2 = '20200615', @sd VARCHAR(10) = '20200615' AS SELECT V FROM dbo.{c.Table} WHERE {c.Predicate};\nGO\n"));

    public static TheoryData<string> CaseNames() => [.. Cases.Select(c => c.Name)];

    [Theory]
    [MemberData(nameof(CaseNames))]
    public async Task ScannerFlagsAWrappedPartitioningColumnExactlyWhereTheEngineReadsEveryPartition(string name)
    {
        var match = Cases.Single(c => c.Name == name);
        if (match.Accessed is { } expected)
        {
            var plan = XDocument.Parse(await CaptureActualPlanAsync($"EXEC dbo.P_{name};"));
            var accessed = PartitionsAccessed(plan, match.Table);
            Assert.Equal(expected, accessed);
            Assert.Equal(match.Eliminates, accessed < TotalPartitions);
        }

        var report = await EngineAuthoritativeScan.ScanOnAsync(FullDdl, Options, null);
        var flagged = report.FindingsByRuleId.Values.SelectMany(findings => findings).OfType<SargabilityFinding>()
            .Any(f => f.Kind == SargabilityFindingKind.PartitionEliminationLost && f.SourcePath == $"dbo.P_{name}");

        Assert.Equal(match.Flagged, flagged);
    }

    private static int PartitionsAccessed(XDocument plan, string table) =>
        OperatorsOn(plan, table)
            .SelectMany(op => op.Descendants(ShowPlan.Ns + "PartitionsAccessed"))
            .Select(access => int.Parse((string)access.Attribute("PartitionCount")!, CultureInfo.InvariantCulture))
            .DefaultIfEmpty(0)
            .Max();

    private static IEnumerable<XElement> OperatorsOn(XDocument plan, string table) =>
        plan.Descendants(ShowPlan.Ns + "RelOp")
            .Where(op => op.Elements().SelectMany(e => e.Elements(ShowPlan.Ns + "Object"))
                .Any(o => string.Equals(((string?)o.Attribute("Table"))?.Trim('[', ']'), table, StringComparison.OrdinalIgnoreCase)));
}

public sealed class PartitionEliminationLostOnDockerTests : PartitionEliminationLostEngineAgreementTests
{
}

public sealed class PartitionEliminationLostOnLatestTests : PartitionEliminationLostEngineAgreementTests
{
    protected override SqlServerOptions Options => SqlServerOptions.LocalDockerLatest;
}
