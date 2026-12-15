using SilentScan.Core.Predicates;
using SilentScan.Tests.Support;
using SilentScan.Verify.Oracle;

namespace SilentScan.Tests.Predicates;

[Trait("Category", "Oracle")]
[Trait("Rule", FindingRuleIds.ScalarUdfPredicateInvocationRuleId)]
public sealed class ScalarUdfThreePartSynonymEngineAgreementTests : OracleTestFixture
{
    private const string Probe = "SELECT V FROM dbo.T WHERE dbo.FnSyn(V) = 1;";

    protected override string Ddl => """
        CREATE TABLE dbo.T (V INT NOT NULL);
        GO
        CREATE FUNCTION dbo.Fn(@x INT) RETURNS INT AS BEGIN DECLARE @i INT = 0; WHILE @i < 0 SET @i += 1; RETURN @x + 1; END;
        GO
        DECLARE @definition nvarchar(max) = N'CREATE SYNONYM dbo.FnSyn FOR ' + QUOTENAME(DB_NAME()) + N'.dbo.Fn';
        CREATE TABLE dbo.SynonymAnchor (Id int NOT NULL);
        EXEC (@definition);
        GO
        CREATE PROCEDURE dbo.P AS SELECT V FROM dbo.T WHERE dbo.FnSyn(V) = 1;
        """;

    [Fact]
    public async Task ThreePartSynonymOfAScalarFunctionIsReportedWhereTheEngineCallsTheFunctionPerRow()
    {
        var planXml = await new PlanXmlCapture(Options).CaptureAsync(DatabaseName, Probe);
        Assert.Contains("[Fn]", planXml);

        var report = await EngineAuthoritativeScan.ScanAsync(Ddl);
        Assert.Contains(
            report.FindingsByRuleId.Values.SelectMany(findings => findings).OfType<ScalarUdfFinding>(),
            finding => finding.Kind == ScalarUdfFindingKind.PredicateInvocation && finding.FunctionQualifiedName == "dbo.Fn");
    }
}
