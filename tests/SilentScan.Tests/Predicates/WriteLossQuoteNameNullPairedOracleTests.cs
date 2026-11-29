using SilentScan.Core.Predicates;
using SilentScan.Tests.Support;

namespace SilentScan.Tests.Predicates;

[Trait("Category", "Oracle")]
[Trait("Rule", FindingRuleIds.WriteLossQuoteNameNullRuleId)]
public sealed class WriteLossQuoteNameNullPairedOracleTests : RuleOracle
{
    private const string Firing = "argument-that-can-pass-the-limit";

    protected override IReadOnlyList<Func<IFinding, IFinding>> ClaimMutations { get; } =
    [
        finding => ((WriteLossFinding)finding) with { ColumnName = "@other" },
        finding => ((WriteLossFinding)finding) with { SourcePath = "dbo.Other" },
    ];

    protected override IReadOnlyList<OracleCase> FiringCases { get; } =
    [
        new(Firing, Module("NVARCHAR(500)", "@src"), "EXEC dbo.P;"),
    ];

    protected override IReadOnlyList<SilentCase> SilentCases { get; } =
    [
        new(new("argument-cut-to-the-limit-first", Module("NVARCHAR(500)", "LEFT(@src, 128)"), "EXEC dbo.P;"), Firing, OwnSetup: true),
    ];

    private static string Module(string type, string argument) =>
        $"CREATE PROCEDURE dbo.P AS BEGIN DECLARE @src {type} = REPLICATE('a', 200); SELECT QUOTENAME({argument}) AS V; END\nGO\n";
}
