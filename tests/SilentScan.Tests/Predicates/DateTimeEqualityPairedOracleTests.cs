using SilentScan.Core.Predicates;
using SilentScan.Tests.Support;

namespace SilentScan.Tests.Predicates;

[Trait("Category", "Oracle")]
[Trait("Rule", FindingRuleIds.DateTimeEqualityRuleId)]
public sealed class DateTimeEqualityPairedOracleTests : RuleOracle
{
    private const string Firing = "datetime-equals-finer-type";

    protected override IReadOnlyList<Func<IFinding, IFinding>> ClaimMutations { get; } =
    [
        finding => ((DateTimeEqualityFinding)finding) with { FinerOperand = "@other" },
        finding => ((DateTimeEqualityFinding)finding) with { SourcePath = "dbo.Other" },
    ];

    protected override IReadOnlyList<OracleCase> FiringCases { get; } =
    [
        Case(Firing, "DATETIME2(3)", "At = @at"),
        Case("six-decimal-places", "DATETIME2(6)", "At = @at", proves: Firing),
        Case("copy-of-the-stored-value", "DATETIME2(7)", "At = @at", "@source", Firing),
    ];

    protected override IReadOnlyList<SilentCase> SilentCases { get; } =
    [
        new(Case("scale-below-milliseconds", "DATETIME2(2)", "At = @at"), Firing, OwnSetup: true),
        new(Case("range-comparison", "DATETIME2(3)", "At >= @at"), Firing, OwnSetup: true),
        new(Case("converted-to-datetime", "DATETIME2(3)", "At = CAST(@at AS DATETIME)"), Firing, OwnSetup: true),
    ];

    private static OracleCase Case(string name, string type, string predicate, string initialValue = "'2024-01-01T10:00:00.013'", string? proves = null) =>
        new(
            name,
            "CREATE TABLE dbo.Events (Id INT NOT NULL, At DATETIME NOT NULL);\nGO\nINSERT dbo.Events (Id, At) VALUES (1, '2024-01-01T10:00:00.013');\nGO\n"
            + $"CREATE PROCEDURE dbo.P AS BEGIN DECLARE @source DATETIME = '2024-01-01T10:00:00.013'; DECLARE @at {type} = {initialValue}; SELECT Id FROM dbo.Events WHERE {predicate}; END\nGO\n",
            "EXEC dbo.P;",
            proves);
}
