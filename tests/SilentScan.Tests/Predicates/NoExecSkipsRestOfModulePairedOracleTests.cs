using SilentScan.Core.Predicates;
using SilentScan.Tests.Support;

namespace SilentScan.Tests.Predicates;

[Trait("Category", "Oracle")]
[Trait("Rule", FindingRuleIds.ControlFlowRiskNoExecSkipsRestOfModuleRuleId)]
public sealed class NoExecSkipsRestOfModulePairedOracleTests : RuleOracle
{
    private const string Statement = "EXEC dbo.P;";

    protected override IReadOnlyList<Func<IFinding, IFinding>> ClaimMutations { get; } =
    [
        finding => ((ControlFlowRiskFinding)finding) with { SourcePath = "dbo.Other" },
        finding => ((ControlFlowRiskFinding)finding) with { RewritableFragmentText = "NeverWritten()" },
    ];

    protected override IReadOnlyList<OracleCase> FiringCases { get; } =
    [
        new("fmtonly-on-before-data-change", Module("SET FMTONLY ON;\nUPDATE dbo.T SET I = I + 1;\nSET FMTONLY OFF;\nSELECT I FROM dbo.T;"), Statement),
        new("select-after-noexec", Module("SET NOEXEC ON;\nSELECT I FROM dbo.T ORDER BY I;"), Statement),
        new("update-after-noexec", Module("SET NOEXEC ON;\nUPDATE dbo.T SET I = I + 1;\nSELECT I FROM dbo.T;"), Statement),
        new("noexec-inside-a-nested-block", Module("BEGIN\nSET NOEXEC ON;\nEND\nSELECT I FROM dbo.T;"), Statement),
        new("variable-assigned-after-noexec", Module("DECLARE @V INT = 0;\nSET NOEXEC ON;\nSET @V = 5;\nSELECT @V AS V;"), Statement),
        new("dynamic-sql-after-noexec", Module("SET NOEXEC ON;\nEXEC ('SELECT I FROM dbo.T');"), Statement),
    ];

    protected override IReadOnlyList<SilentCase> SilentCases { get; } =
    [
        new(new("noexec-turned-off-before-the-statement", Module("SET NOEXEC ON;\nSET NOEXEC OFF;\nSELECT I FROM dbo.T;"), Statement), "select-after-noexec", OwnSetup: true),
        new(new("noexec-is-the-last-statement", Module("SELECT I FROM dbo.T;\nSET NOEXEC ON;"), Statement), "select-after-noexec", OwnSetup: true),
        new(new("noexec-off-only", Module("SET NOEXEC OFF;\nSELECT I FROM dbo.T;"), Statement), "select-after-noexec", OwnSetup: true),
        new(new("noexec-set-conditionally", Module("DECLARE @F BIT = 0;\nIF @F = 1 SET NOEXEC ON;\nSELECT I FROM dbo.T;"), Statement), "select-after-noexec", OwnSetup: true),
    ];

    private static string Module(string body) =>
        "CREATE TABLE dbo.T (I INT NOT NULL);\nGO\nINSERT INTO dbo.T (I) VALUES (1);\nGO\n"
        + $"CREATE PROCEDURE dbo.P AS BEGIN\n{body}\nEND\nGO\n";
}
