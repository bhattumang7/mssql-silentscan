using SilentScan.Core.Predicates;
using SilentScan.Tests.Support;

namespace SilentScan.Tests.Predicates;

[Trait("Category", "Oracle")]
[Trait("Rule", FindingRuleIds.BoundedStringBuiltinTruncationReplaceResultTruncatedRuleId)]
public sealed class ReplaceTruncationPairedOracleTests : RuleOracle
{
    private const string Setup = """
        CREATE TABLE dbo.T (Id INT NOT NULL PRIMARY KEY);
        GO
        """;

    private const string Truncating = "growing-replacement-past-cap";

    private const string WidenedByUnicode = "unicode-replacement-widens-the-cap";

    protected override IReadOnlyList<string> ScannerOnlyForms { get; } = [StatementForms.Procedure, StatementForms.View];

    protected override IReadOnlyList<Func<IFinding, IFinding>> ClaimMutations { get; } =
    [
        finding => ((BoundedStringBuiltinTruncationFinding)finding) with { FunctionName = "SPACE" },
    ];

    protected override IReadOnlyList<OracleCase> FiringCases { get; } =
    [
        new(WidenedByUnicode, Setup, $"SELECT LEN(REPLACE('{new string('a', 2000)}', 'a', N'bbb')) AS L;"),
        new(Truncating, Setup, "SELECT LEN(REPLACE('xxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxx', 'x', 'yyyyyyyyyyyyyyyyyyyyyyyyyyyyyyyyyyyyyyyyyyyyyyyyyyyyyyyyyyyyyyyyyyyyyyyyyyyyyyyyyyyyyyyyyyyyyyyyyyyy')) AS L;"),
    ];

    protected override IReadOnlyList<SilentCase> SilentCases { get; } =
    [
        new(new("result-within-cap", Setup, "SELECT LEN(REPLACE('abcabcabc', 'abc', 'x')) AS L;"), Truncating),
        new(new("unicode-replacement-within-the-widened-cap", Setup, $"SELECT LEN(REPLACE('{new string('a', 2000)}', 'a', N'bb')) AS L;"), WidenedByUnicode),
    ];
}
