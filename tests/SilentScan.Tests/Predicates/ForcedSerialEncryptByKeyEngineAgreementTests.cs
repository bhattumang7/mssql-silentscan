using System.Xml.Linq;
using SilentScan.Core.Predicates;
using SilentScan.Tests.Support;
using SilentScan.Verify;

namespace SilentScan.Tests.Predicates;

[Trait("Category", "Oracle")]
[Trait("Rule", FindingRuleIds.ForcedSerialNonParallelizableIntrinsicRuleId)]
public abstract class ForcedSerialEncryptByKeyEngineAgreementTests : OracleTestFixture
{
    private const string IntrinsicReason = "NonParallelizableIntrinsicFunction";

    private const string SelectShape = "SELECT Grp, COUNT_BIG(*) AS Cnt FROM dbo.Big AS a WHERE {0} AND a.Id IN (SELECT Id FROM dbo.Big WHERE Grp > 0) GROUP BY Grp;";

    private static readonly (string Name, string Predicate, bool Serial, string Shape)[] Cases =
    [
        ("EncryptByKey", "ENCRYPTBYKEY(@g, CAST(Id AS VARBINARY(8))) IS NOT NULL", true, SelectShape),
        ("DecryptByKey", "DECRYPTBYKEY(CAST(Id AS VARBINARY(8))) IS NULL", false, SelectShape),
        ("UserFunctionNamedObjectId", "dbo.OBJECT_ID(Id) IS NOT NULL", false, SelectShape),
        ("UpdateWithObjectId", "OBJECT_ID(N'dbo.Big') IS NOT NULL", true, "UPDATE a SET Pad = 'y' FROM dbo.Big AS a WHERE {0} AND a.Id IN (SELECT Id FROM dbo.Big WHERE Grp > 0);"),
        ("DeleteWithObjectId", "OBJECT_ID(N'dbo.Big') IS NOT NULL", true, "DELETE a FROM dbo.Big AS a WHERE {0} AND a.Id IN (SELECT Id FROM dbo.Big WHERE Grp > 0);"),
        ("UpdateWithoutIntrinsic", "a.Grp >= 0", false, "UPDATE a SET Pad = 'y' FROM dbo.Big AS a WHERE {0} AND a.Id IN (SELECT Id FROM dbo.Big WHERE Grp > 0);"),
    ];

    protected override string Ddl => FullDdl;

    private static string FullDdl =>
        "CREATE TABLE dbo.Big (Id INT NOT NULL, Grp INT NOT NULL, Pad CHAR(100) NOT NULL DEFAULT 'x');\nGO\n"
        + "CREATE FUNCTION dbo.OBJECT_ID(@x INT) RETURNS INT AS BEGIN RETURN @x + 1; END\nGO\n"
        + "INSERT INTO dbo.Big (Id, Grp) SELECT TOP (60000) ROW_NUMBER() OVER (ORDER BY (SELECT 1)), ROW_NUMBER() OVER (ORDER BY (SELECT 1)) % 100 FROM sys.all_columns AS a CROSS JOIN sys.all_columns AS b;\nGO\n"
        + string.Concat(Cases.Select(c => $"CREATE PROCEDURE dbo.P_{c.Name} AS BEGIN DECLARE @g UNIQUEIDENTIFIER = NEWID(); {Query(c.Shape, c.Predicate)} END\nGO\n"));

    public static TheoryData<string> CaseNames() => [.. Cases.Select(c => c.Name)];

    private static string Query(string shape, string predicate) => shape.Replace("{0}", predicate, StringComparison.Ordinal);

    [Theory]
    [MemberData(nameof(CaseNames))]
    public async Task ScannerFlagsTheFunctionExactlyWhereTheEnginePlansTheQuerySerialBecauseOfAnIntrinsic(string name)
    {
        var match = Cases.Single(c => c.Name == name);
        var plan = await PlanInSessionAsync(string.Empty, "DECLARE @g UNIQUEIDENTIFIER = NEWID(); " + Query(match.Shape, match.Predicate));
        var reason = plan.Descendants().Where(e => e.Name.LocalName == "QueryPlan").Select(e => (string?)e.Attribute("NonParallelPlanReason")).FirstOrDefault(r => r is not null);

        var report = await EngineAuthoritativeScan.ScanOnAsync(FullDdl, Options, null);
        var flagged = report.FindingsByRuleId.Values.SelectMany(findings => findings).OfType<ForcedSerialFinding>()
            .Any(f => f.Kind == ForcedSerialFindingKind.NonParallelizableIntrinsic && f.SourcePath == $"dbo.P_{name}");

        Assert.Equal(match.Serial ? IntrinsicReason : null, reason);
        Assert.Equal(match.Serial, flagged);
    }
}

public sealed class ForcedSerialEncryptByKeyOnDockerTests : ForcedSerialEncryptByKeyEngineAgreementTests
{
}

public sealed class ForcedSerialEncryptByKeyOnLatestTests : ForcedSerialEncryptByKeyEngineAgreementTests
{
    protected override SqlServerOptions Options => SqlServerOptions.LocalDockerLatest;
}
