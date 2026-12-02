using SilentScan.Core.Predicates;
using SilentScan.Tests.Support;

namespace SilentScan.Tests.Predicates;

[Trait("Category", "Oracle")]
[Trait("Rule", FindingRuleIds.ControlFlowRiskDynamicSetHasNoEffectRuleId)]
public sealed class DynamicSetHasNoEffectPairedOracleTests : RuleOracle
{
    private const string DateFirst = "exec-of-a-datefirst-string";

    private const string Statement = "EXEC dbo.P;";

    protected override IReadOnlyList<Func<IFinding, IFinding>> ClaimMutations { get; } =
    [
        finding => ((ControlFlowRiskFinding)finding) with { SourcePath = "dbo.Other" },
        finding => ((ControlFlowRiskFinding)finding) with { RewritableFragmentText = "EXEC ('SET DATEFIRST 5');" },
    ];

    protected override IReadOnlyList<OracleCase> FiringCases { get; } =
    [
        new(DateFirst, Module("EXEC ('SET DATEFIRST 3');"), Statement),
        new("sp-executesql-of-a-dateformat-string", DateFormatModule("EXEC sp_executesql N'SET DATEFORMAT dmy';"), Statement),
    ];

    protected override IReadOnlyList<SilentCase> SilentCases { get; } =
    [
        new(new("exec-of-a-string-with-a-statement", Module("EXEC ('SET DATEFIRST 3; SELECT @@DATEFIRST AS Inside');"), Statement), DateFirst, OwnSetup: true),
        new(new("exec-of-a-context-info-string", Module("EXEC ('SET CONTEXT_INFO 0x01');"), Statement), DateFirst, OwnSetup: true),
    ];

    private static string Module(string call) =>
        $"CREATE PROCEDURE dbo.P AS BEGIN\n{call}\nSELECT @@DATEFIRST AS V;\nEND\nGO\n";

    private static string DateFormatModule(string call) =>
        $"CREATE PROCEDURE dbo.P AS BEGIN\n{call}\nSELECT CAST('01/02/2024' AS DATETIME) AS V;\nEND\nGO\n";
}
