using SilentScan.Core.Predicates;
using SilentScan.Tests.Support;

namespace SilentScan.Tests.Predicates;

[Trait("Category", "Oracle")]
[Trait("Rule", FindingRuleIds.StringConcatNullRuleId)]
public sealed class StringConcatNullPairedOracleTests : RuleOracle
{
    private const string Setup = """
        CREATE TABLE dbo.T (Id INT NOT NULL, A VARCHAR(10) NULL, B VARCHAR(10) NOT NULL, C VARCHAR(10) NOT NULL);
        GO
        INSERT INTO dbo.T (Id, A, B, C) VALUES (1, 'x', 'y', 'z'), (2, NULL, 'p', 'q');
        GO
        CREATE TABLE dbo.J (K VARCHAR(10) NULL);
        GO
        INSERT INTO dbo.J (K) VALUES ('x'), (NULL);
        GO
        """;

    private const string TwoOperands = "select-concat-nullable-column";

    private const string ThreeOperands = "three-operand-chain";

    private const string Exec = "EXEC dbo.Acc;";

    private static IFinding OverNotNullColumn(IFinding finding) =>
        ((StringConcatNullFinding)finding) with { ColumnName = "C" };

    private static string Accumulate(string assignment, string filter = "") =>
        Setup + $"\nCREATE PROCEDURE dbo.Acc AS BEGIN DECLARE @s VARCHAR(100) = ''; SELECT {assignment} FROM dbo.T{filter}; SELECT @s AS Joined; END\nGO\n";

    protected override IReadOnlyList<Func<IFinding, IFinding>> ClaimMutations { get; } =
    [
        OverNotNullColumn,
        finding => ((StringConcatNullFinding)finding) with { TableQualifiedName = "dbo.Other" },
    ];

    protected override IReadOnlyList<OracleCase> FiringCases { get; } =
    [
        new(TwoOperands, Setup, "SELECT B + A AS Joined FROM dbo.T;"),
        new(ThreeOperands, Setup, "SELECT B + ' ' + A AS Joined FROM dbo.T;"),
        new("accumulator-add-assignment", Accumulate("@s += A"), Exec),
        new("accumulator-self-reference", Accumulate("@s = @s + A"), Exec),
        new("accumulator-chain-assignment", Accumulate("@s += B + A"), Exec),
    ];

    protected override IReadOnlyList<SilentCase> SilentCases { get; } =
    [
        new(
            new(
                "option-off-in-both-branches",
                Setup + "\nCREATE PROCEDURE dbo.Branches AS BEGIN IF 1 = 1 SET CONCAT_NULL_YIELDS_NULL OFF ELSE SET CONCAT_NULL_YIELDS_NULL OFF; SELECT B + A AS Joined FROM dbo.T; END\nGO\n",
                "EXEC dbo.Branches;"),
            TwoOperands,
            OwnSetup: true),
        new(new("column-not-null", Setup, "SELECT B + C AS Joined FROM dbo.T;"), TwoOperands, OverNotNullColumn),
        new(new("accumulator-guarded", Accumulate("@s += ISNULL(A, '')"), Exec), TwoOperands, OwnSetup: true),
        new(new("accumulator-not-null-column", Accumulate("@s += C"), Exec), TwoOperands, OverNotNullColumn, OwnSetup: true),
        new(new("accumulator-filtered", Accumulate("@s += A", " WHERE A IS NOT NULL"), Exec), TwoOperands, OwnSetup: true),
        new(new("isnull-guard", Setup, "SELECT B + ISNULL(A, '') AS Joined FROM dbo.T;"), TwoOperands),
        new(new("coalesce-guard", Setup, "SELECT B + COALESCE(A, '') AS Joined FROM dbo.T;"), TwoOperands),
        new(new("is-not-null-filter", Setup, "SELECT B + A AS Joined FROM dbo.T WHERE A IS NOT NULL;"), TwoOperands),
        new(new("null-rejecting-comparison", Setup, "SELECT B + A AS Joined FROM dbo.T WHERE A <> 'zzz';"), TwoOperands),
        new(new("null-rejecting-like", Setup, "SELECT B + A AS Joined FROM dbo.T WHERE A LIKE '%';"), TwoOperands),
        new(new("null-rejecting-in", Setup, "SELECT B + A AS Joined FROM dbo.T WHERE A IN ('', 'x');"), TwoOperands),
        new(new("null-rejecting-between", Setup, "SELECT B + A AS Joined FROM dbo.T WHERE A BETWEEN '' AND 'zzz';"), TwoOperands),
        new(new("null-rejecting-not-like", Setup, "SELECT B + A AS Joined FROM dbo.T WHERE A NOT LIKE 'zzz';"), TwoOperands),
        new(new("null-rejecting-not-in", Setup, "SELECT B + A AS Joined FROM dbo.T WHERE A NOT IN ('zzz');"), TwoOperands),
        new(new("null-rejecting-having", Setup, "SELECT B + A AS Joined FROM dbo.T GROUP BY A, B HAVING A > '';"), TwoOperands),
        new(new("filtered-in-a-cte", Setup, "WITH F AS (SELECT A, B FROM dbo.T WHERE A IS NOT NULL) SELECT B + A AS Joined FROM F;"), TwoOperands),
        new(new("filtered-in-a-derived-table", Setup, "SELECT B + A AS Joined FROM (SELECT A, B FROM dbo.T WHERE A IS NOT NULL) AS F;"), TwoOperands),
        new(new("null-rejecting-inner-join", Setup, "SELECT B + A AS Joined FROM dbo.T INNER JOIN dbo.J ON K = A;"), TwoOperands),
    ];
}
