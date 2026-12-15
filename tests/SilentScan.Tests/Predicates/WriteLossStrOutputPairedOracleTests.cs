using SilentScan.Core.Predicates;
using SilentScan.Tests.Support;

namespace SilentScan.Tests.Predicates;

[Trait("Category", "Oracle")]
[Trait("Rule", FindingRuleIds.WriteLossStrOutputRuleId)]
public sealed class WriteLossStrOutputPairedOracleTests : RuleOracle
{
    private const string Firing = "number-that-can-outgrow-the-requested-width";

    protected override IReadOnlyList<Func<IFinding, IFinding>> ClaimMutations { get; } =
    [
        finding => ((WriteLossFinding)finding) with { ColumnName = "@other" },
        finding => ((WriteLossFinding)finding) with { SourcePath = "dbo.Other" },
    ];

    protected override IReadOnlyList<OracleCase> FiringCases { get; } =
    [
        new(Firing, Module("BIGINT", "12345678901234567", "STR(@src)"), "EXEC dbo.P;"),
        new("signed-integer-minimum-at-the-default-width", Module("INT", "-2147483648", "STR(@src)"), "EXEC dbo.P;"),
        new("decimal-fraction-rounded-away-by-the-default-decimals", Module("DECIMAL(10,2)", "1234.56", "STR(@src)"), "EXEC dbo.P;"),
        new("wide-decimal-read-through-a-float", Module("DECIMAL(20,5)", "123456789012345.67891", "STR(@src, 30, 5)"), "EXEC dbo.P;"),
    ];

    protected override IReadOnlyList<SilentCase> SilentCases { get; } =
    [
        new(new("number-converted-without-str", Module("BIGINT", "12345678901234567", "CONVERT(VARCHAR(50), @src)"), "EXEC dbo.P;"), Firing, OwnSetup: true),
        new(new("unsigned-integer-filling-the-width", Module("TINYINT", "255", "STR(@src, 3)"), "EXEC dbo.P;"), Firing, OwnSetup: true),
        new(new("decimal-keeping-sign-digits-and-scale", Module("DECIMAL(5,2)", "-123.45", "STR(@src, 7, 2)"), "EXEC dbo.P;"), Firing, OwnSetup: true),
    ];

    private static string Module(string type, string value, string expression) =>
        $"CREATE PROCEDURE dbo.P AS BEGIN DECLARE @src {type} = {value}; SELECT {expression} AS V; END\nGO\n";
}
