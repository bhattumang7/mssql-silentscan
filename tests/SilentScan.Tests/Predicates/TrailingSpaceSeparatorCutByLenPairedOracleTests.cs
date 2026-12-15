using SilentScan.Core.Predicates;
using SilentScan.Tests.Support;

namespace SilentScan.Tests.Predicates;

[Trait("Category", "Oracle")]
[Trait("Rule", FindingRuleIds.ControlFlowRiskTrailingSpaceSeparatorCutByLenRuleId)]
public sealed class TrailingSpaceSeparatorCutByLenPairedOracleTests : RuleOracle
{
    private const string Statement = "EXEC dbo.P;";

    protected override IReadOnlyList<Func<IFinding, IFinding>> ClaimMutations { get; } =
    [
        finding => ((ControlFlowRiskFinding)finding) with { SourcePath = "dbo.Other" },
        finding => ((ControlFlowRiskFinding)finding) with { RewritableFragmentText = "NeverWritten()" },
    ];

    protected override IReadOnlyList<OracleCase> FiringCases { get; } =
    [
        new("whole-separator-removed", Module("LEFT(@s, LEN(@s) - 2)"), Statement),
        new("substring-form", Module("SUBSTRING(@s, 1, LEN(@s) - 2)"), Statement),
    ];

    protected override IReadOnlyList<SilentCase> SilentCases { get; } =
    [
        new(new("measured-with-datalength", Module("LEFT(@s, DATALENGTH(@s) - 2)"), Statement), "whole-separator-removed", OwnSetup: true),
        new(new("separator-without-a-trailing-space", Module("LEFT(@s, LEN(@s) - 1)", ","), Statement), "whole-separator-removed", OwnSetup: true),
    ];

    private static string Module(string expression, string separator = ", ") =>
        "CREATE TABLE dbo.T (I INT NOT NULL, Name VARCHAR(20) NOT NULL);\nGO\nINSERT INTO dbo.T (I, Name) VALUES (1, 'apple'), (2, 'pear');\nGO\n"
        + $"CREATE PROCEDURE dbo.P AS BEGIN\nDECLARE @s VARCHAR(100) = '';\nSELECT @s = @s + Name + '{separator}' FROM dbo.T ORDER BY I;\nSELECT {expression} AS V;\nEND\nGO\n";
}
