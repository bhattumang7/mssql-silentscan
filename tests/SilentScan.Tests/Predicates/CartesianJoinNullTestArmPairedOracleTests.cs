using SilentScan.Core.Predicates;
using SilentScan.Tests.Support;

namespace SilentScan.Tests.Predicates;

[Trait("Category", "Oracle")]
[Trait("Rule", FindingRuleIds.CartesianJoinNullTestArmRuleId)]
public sealed class CartesianJoinNullTestArmPairedOracleTests : RuleOracle
{
    private const string Firing = "equality-only-beside-a-null-test";

    private const string Setup =
        """
        CREATE TABLE dbo.A (Id INT NOT NULL PRIMARY KEY, K INT NULL, N INT NOT NULL);
        CREATE TABLE dbo.B (Id INT NOT NULL PRIMARY KEY, K INT NULL, N INT NOT NULL);
        GO
        INSERT dbo.A SELECT TOP (20000) ROW_NUMBER() OVER (ORDER BY (SELECT NULL)), ROW_NUMBER() OVER (ORDER BY (SELECT NULL)), ROW_NUMBER() OVER (ORDER BY (SELECT NULL))
        FROM sys.all_objects x CROSS JOIN sys.all_objects y;
        INSERT dbo.B SELECT Id, K, N FROM dbo.A;
        """;

    private const string Select = "SELECT a.Id, b.Id AS Other FROM [dbo].[A] a JOIN [dbo].[B] b ON ";

    protected override IReadOnlyList<string> ScannerOnlyForms => [StatementForms.Procedure, StatementForms.View, StatementForms.DynamicSql, StatementForms.CommonTableExpression, StatementForms.DerivedTable, StatementForms.BracketedNames];

    protected override IReadOnlyList<Func<IFinding, IFinding>> ClaimMutations { get; } =
    [
        finding => ((CartesianJoinFinding)finding) with { FirstTableQualifiedName = "dbo.Other" },
        finding => ((CartesianJoinFinding)finding) with { SecondTableQualifiedName = "dbo.Other" },
    ];

    protected override IReadOnlyList<OracleCase> FiringCases { get; } =
    [
        new(Firing, Setup, Select + "a.K = b.K OR b.K IS NULL;"),
    ];

    protected override IReadOnlyList<SilentCase> SilentCases { get; } =
    [
        new(new("another-equality-term", Setup, Select + "a.N = b.N AND (a.K = b.K OR b.K IS NULL);"), Firing),
        new(new("null-safe-equality", Setup, Select + "a.K = b.K OR (a.K IS NULL AND b.K IS NULL);"), Firing),
        new(new("null-test-on-a-not-null-column", Setup, Select + "a.N = b.N OR b.N IS NULL;"), Firing),
    ];
}
