using SilentScan.Core.Predicates;
using SilentScan.Tests.Support;

namespace SilentScan.Tests.Predicates;

[Trait("Category", "Oracle")]
[Trait("Rule", FindingRuleIds.EditDistanceCappedComparisonRuleId)]
public sealed class EditDistanceCappedComparisonPairedOracleTests : RuleOracle
{
    private const string Setup = """
        ALTER DATABASE SCOPED CONFIGURATION SET PREVIEW_FEATURES = ON;
        GO
        CREATE TABLE dbo.T (A VARCHAR(20) NOT NULL, B VARCHAR(20) NOT NULL);
        GO
        INSERT INTO dbo.T (A, B) VALUES ('abcdef', 'uvwxyz'), ('same', 'same');
        GO
        """;

    private const string Above = "comparison-above-the-cap";

    private const string GreaterThanTheCap = "greater-than-the-cap";

    protected override IReadOnlyList<string> ScannerOnlyForms { get; } = [StatementForms.Procedure, StatementForms.View];

    protected override IReadOnlyList<Func<IFinding, IFinding>> ClaimMutations { get; } =
    [
        finding => ((EditDistanceCappedComparisonFinding)finding) with { UncappedCallText = ((EditDistanceCappedComparisonFinding)finding).CallText },
        finding => ((EditDistanceCappedComparisonFinding)finding) with { CallText = "EDIT_DISTANCE(A, B, 9)" },
    ];

    protected override IReadOnlyList<OracleCase> FiringCases { get; } =
    [
        new(GreaterThanTheCap, Setup, "SELECT A FROM dbo.T WHERE EDIT_DISTANCE(A, B, 2) > 2;", Above),
        new("at-least-above-the-cap", Setup, "SELECT A FROM dbo.T WHERE EDIT_DISTANCE(A, B, 2) >= 3;", Above),
        new("equals-above-the-cap", Setup, "SELECT A FROM dbo.T WHERE EDIT_DISTANCE(A, B, 2) = 6;", Above),
        new("constant-written-first", Setup, "SELECT A FROM dbo.T WHERE 2 < EDIT_DISTANCE(A, B, 2);", Above),
    ];

    protected override IReadOnlyList<SilentCase> SilentCases { get; } =
    [
        new(new("at-least-the-cap", Setup, "SELECT A FROM dbo.T WHERE EDIT_DISTANCE(A, B, 2) >= 2;", "comparison-reaches-the-cap"), GreaterThanTheCap),
        new(new("greater-than-below-the-cap", Setup, "SELECT A FROM dbo.T WHERE EDIT_DISTANCE(A, B, 2) > 1;", "comparison-below-the-cap"), GreaterThanTheCap),
    ];
}
