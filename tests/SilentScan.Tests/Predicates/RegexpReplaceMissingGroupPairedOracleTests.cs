using SilentScan.Core.Predicates;
using SilentScan.Tests.Support;

namespace SilentScan.Tests.Predicates;

[Trait("Category", "Oracle")]
[Trait("Rule", FindingRuleIds.RegexpReplaceMissingGroupRuleId)]
public sealed class RegexpReplaceMissingGroupPairedOracleTests : RuleOracle
{
    private const string Setup = """
        CREATE TABLE dbo.T (Code VARCHAR(20) NOT NULL);
        GO
        INSERT INTO dbo.T (Code) VALUES ('abc');
        GO
        """;

    private const string Beyond = "reference-beyond-the-capture-groups";

    protected override IReadOnlyList<string> ScannerOnlyForms { get; } = [StatementForms.Procedure, StatementForms.View];

    protected override IReadOnlyList<Func<IFinding, IFinding>> ClaimMutations { get; } =
    [
        finding => ((RegexpReplaceBackreferenceFinding)finding) with { Token = @"\1" },
    ];

    protected override IReadOnlyList<OracleCase> FiringCases { get; } =
    [
        new(Beyond, Setup, @"SELECT REGEXP_REPLACE(Code, '(b)', '<\1\2>') AS R FROM dbo.T;"),
    ];

    protected override IReadOnlyList<SilentCase> SilentCases { get; } =
    [
        new(new("reference-to-an-existing-group", Setup, @"SELECT REGEXP_REPLACE(Code, '(b)(c)', '<\1\2>') AS R FROM dbo.T;"), Beyond),
        new(new("doubled-backslash", Setup, @"SELECT REGEXP_REPLACE(Code, '(b)', '<\1\\2>') AS R FROM dbo.T;"), Beyond),
    ];
}
