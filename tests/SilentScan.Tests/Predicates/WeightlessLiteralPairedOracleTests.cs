using SilentScan.Core.Predicates;
using SilentScan.Tests.Support;

namespace SilentScan.Tests.Predicates;

[Trait("Category", "Oracle")]
[Trait("Rule", FindingRuleIds.WeightlessLiteralRuleId)]
public sealed class WeightlessLiteralPairedOracleTests : RuleOracle
{
    private const string Rows = "INSERT INTO dbo.T (Name) VALUES (N''), (N'a'), (NCHAR(0xD83D) + NCHAR(0xDE01));\nGO\n";

    private const string Legacy = "CREATE TABLE dbo.T (Name NVARCHAR(40) COLLATE Latin1_General_CI_AS NOT NULL);\nGO\n" + Rows;

    private const string Weighing = "CREATE TABLE dbo.T (Name NVARCHAR(40) COLLATE Latin1_General_100_CI_AS NOT NULL);\nGO\n" + Rows;

    private const string Equality = "supplementary-literal-against-a-version-80-column";

    private const string Statement = "SELECT * FROM dbo.T WHERE Name = N'\U0001F600';";

    protected override IReadOnlyList<Func<IFinding, IFinding>> ClaimMutations { get; } =
    [
        finding => ((WeightlessLiteralFinding)finding) with { TableQualifiedName = "dbo.Other" },
        finding => ((WeightlessLiteralFinding)finding) with { ColumnName = "Other" },
    ];

    protected override IReadOnlyList<OracleCase> FiringCases { get; } =
    [
        new(Equality, Legacy, Statement),
    ];

    protected override IReadOnlyList<SilentCase> SilentCases { get; } =
    [
        new(new("supplementary-literal-against-a-version-100-column", Weighing, Statement), Equality, OwnSetup: true),
    ];
}
