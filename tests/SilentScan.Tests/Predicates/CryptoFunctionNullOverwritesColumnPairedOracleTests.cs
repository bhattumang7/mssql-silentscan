using SilentScan.Core.Predicates;
using SilentScan.Tests.Support;

namespace SilentScan.Tests.Predicates;

[Trait("Category", "Oracle")]
[Trait("Rule", FindingRuleIds.ControlFlowRiskCryptoFunctionNullOverwritesColumnRuleId)]
public sealed class CryptoFunctionNullOverwritesColumnPairedOracleTests : RuleOracle
{
    private const string Nullable = "crypto-result-assigned-to-nullable-column";

    private const string Statement = "EXEC dbo.P;";

    private const string Update = "UPDATE dbo.Cards SET Enc = ENCRYPTBYKEY(KEY_GUID('no_such_key'), N'x')";

    protected override IReadOnlyList<Func<IFinding, IFinding>> ClaimMutations { get; } =
    [
        finding => ((ControlFlowRiskFinding)finding) with { SourcePath = "dbo.Other" },
        finding => ((ControlFlowRiskFinding)finding) with { RewritableFragmentText = "NeverWritten()" },
    ];

    protected override IReadOnlyList<OracleCase> FiringCases { get; } =
    [
        new(Nullable, Module("NULL", Update + ";"), Statement),
    ];

    protected override IReadOnlyList<SilentCase> SilentCases { get; } =
    [
        new(new("not-null-column", Module("NOT NULL", Update + " WHERE Id = -1;"), Statement), Nullable, OwnSetup: true),
        new(new("result-wrapped-in-isnull", Module("NULL", "UPDATE dbo.Cards SET Enc = ISNULL(ENCRYPTBYKEY(KEY_GUID('no_such_key'), N'x'), Enc);"), Statement), Nullable, OwnSetup: true),
    ];

    private static string Module(string nullability, string update) =>
        $"CREATE TABLE dbo.Cards (Id INT NOT NULL, Enc VARBINARY(100) {nullability});\nGO\nINSERT dbo.Cards (Id, Enc) VALUES (1, 0x01);\nGO\n"
        + $"CREATE PROCEDURE dbo.P AS BEGIN\n{update}\nSELECT COUNT(*) AS C FROM dbo.Cards WHERE Enc IS NULL;\nEND\nGO\n";
}
