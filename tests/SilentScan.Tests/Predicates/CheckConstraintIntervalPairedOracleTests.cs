using SilentScan.Core.Predicates;
using SilentScan.Tests.Support;

namespace SilentScan.Tests.Predicates;

[Trait("Category", "Oracle")]
[Trait("Rule", FindingRuleIds.CheckConstraintPredicateContradictionIntervalRuleId)]
public sealed class CheckConstraintIntervalPairedOracleTests : RuleOracle
{
    private const string Setup = """
        CREATE TABLE dbo.T (Id INT NOT NULL, Qty INT NOT NULL, Loose INT NOT NULL);
        GO
        ALTER TABLE dbo.T ADD CONSTRAINT CK_Qty CHECK (Qty BETWEEN 1 AND 10);
        GO
        ALTER TABLE dbo.T WITH NOCHECK ADD CONSTRAINT CK_Loose CHECK (Loose BETWEEN 1 AND 10);
        GO
        """;

    private const string Disjoint = "predicate-disjoint-from-trusted-check";

    private static IFinding OverUntrustedConstraint(IFinding finding) =>
        ((CheckConstraintPredicateContradictionFinding)finding) with { ColumnName = "Loose", ConstraintName = "CK_Loose" };

    protected override IReadOnlyList<Func<IFinding, IFinding>> ClaimMutations { get; } =
    [
        OverUntrustedConstraint,
        finding => ((CheckConstraintPredicateContradictionFinding)finding) with { TableQualifiedName = "dbo.Other" },
    ];

    protected override IReadOnlyList<OracleCase> FiringCases { get; } =
    [
        new(Disjoint, Setup, "SELECT Id FROM dbo.T WHERE Qty > 100;"),
        new(
            "money-literal-disjoint-from-check",
            "CREATE TABLE dbo.M (Id INT NOT NULL, Price MONEY NOT NULL CONSTRAINT CK_Price CHECK (Price > $10.00));",
            "SELECT Id FROM dbo.M WHERE Price = $5.00;",
            Disjoint),
        new(
            "not-between-check-disjoint",
            "CREATE TABLE dbo.NB (Id INT NOT NULL, Qty INT NOT NULL CONSTRAINT CK_NB CHECK (Qty NOT BETWEEN 1 AND 10));",
            "SELECT Id FROM dbo.NB WHERE Qty = 5;",
            Disjoint),
        new(
            "in-list-check-disjoint",
            "CREATE TABLE dbo.IL (Id INT NOT NULL, Qty INT NOT NULL CONSTRAINT CK_IL CHECK (Qty IN (1, 2, 3)));",
            "SELECT Id FROM dbo.IL WHERE Qty = 5;",
            Disjoint),
        new(
            "not-predicate-check-disjoint",
            "CREATE TABLE dbo.NP (Id INT NOT NULL, Qty INT NOT NULL CONSTRAINT CK_NP CHECK (NOT (Qty = 5)));",
            "SELECT Id FROM dbo.NP WHERE Qty = 5;",
            Disjoint),
    ];

    protected override IReadOnlyList<SilentCase> SilentCases { get; } =
    [
        new(new("predicate-inside-the-check-interval", Setup, "SELECT Id FROM dbo.T WHERE Qty > 5;"), Disjoint),
        new(new("check-constraint-not-trusted", Setup, "SELECT Id FROM dbo.T WHERE Loose > 100;"), Disjoint, OverUntrustedConstraint),
    ];
}
