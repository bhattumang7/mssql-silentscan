using SilentScan.Core.Predicates;
using SilentScan.Tests.Support;

namespace SilentScan.Tests.Predicates;

[Trait("Category", "Oracle")]
[Trait("Rule", FindingRuleIds.VariableAccumulationOrderByExpressionRuleId)]
public sealed class VariableAccumulationOrderByExpressionPairedOracleTests : RuleOracle
{
    private const string Base = """
        CREATE TABLE dbo.T (K INT NOT NULL PRIMARY KEY, S VARCHAR(10) NOT NULL, N INT NOT NULL, M INT NOT NULL);
        GO
        INSERT INTO dbo.T (K, S, N, M) VALUES (1, 'a', 3, 1), (2, 'b', 1, 2), (3, 'c', 2, 3);
        GO
        """;

    private const string FunctionOfColumn = "function-of-column";

    private const string Statement = "EXEC dbo.P;";

    protected override IReadOnlyList<Func<IFinding, IFinding>> ClaimMutations { get; } =
    [
        finding => ((VariableAccumulationOrderByExpressionFinding)finding) with { SourcePath = "dbo.Other" },
        finding => ((VariableAccumulationOrderByExpressionFinding)finding) with { OrderByText = "K" },
    ];

    protected override IReadOnlyList<OracleCase> FiringCases { get; } =
    [
        new(FunctionOfColumn, Module("@r + S", "UPPER(S)"), Statement),
        new("division-or-modulo", Module("@r + S", "N / 2"), Statement),
        new("constant-minus-column", Module("@r + S", "1 - N"), Statement),
        new("two-column-operands", Module("@r + S", "N + M"), Statement),
        new("string-concatenation", Module("@r + S", "S + 'x'"), Statement),
        new("multiply-by-non-positive-constant", Module("@r + S", "N * -1"), Statement),
        new("unary-minus", Module("@r + S", "-N"), Statement),
        new("case-expression", Module("@r + S", "CASE WHEN N > 1 THEN 1 ELSE 0 END"), Statement),
    ];

    protected override IReadOnlyList<SilentCase> SilentCases { get; } =
    [
        new(
            new("plain-column", Module("@r + S", "N"), Statement),
            FunctionOfColumn,
            Differing: finding => ((VariableAccumulationOrderByExpressionFinding)finding) with { OrderByText = "N", ColumnName = "N", Shape = "scalar-function" },
            OwnSetup: true),
        new(
            new("monotone-arithmetic", Module("@r + S", "N + 1"), Statement),
            FunctionOfColumn,
            Differing: finding => ((VariableAccumulationOrderByExpressionFinding)finding) with { OrderByText = "N + 1", ColumnName = "N", Shape = "two-column-operands" },
            OwnSetup: true),
        new(
            new("lossless-conversion", Module("@r + S", "CAST(N AS BIGINT)"), Statement),
            FunctionOfColumn,
            Differing: finding => ((VariableAccumulationOrderByExpressionFinding)finding) with { OrderByText = "CAST(N AS BIGINT)", ColumnName = "N", Shape = "two-column-operands" },
            OwnSetup: true),
        new(
            new("variable-not-read", Module("S", "ABS(M)"), Statement),
            FunctionOfColumn,
            Differing: finding => ((VariableAccumulationOrderByExpressionFinding)finding) with { OrderByText = "ABS(M)", ColumnName = "M", Shape = "scalar-function" },
            OwnSetup: true),
        new(
            new("key-plus-zero", Module("@r + S", "K + 0"), Statement),
            FunctionOfColumn,
            Differing: finding => ((VariableAccumulationOrderByExpressionFinding)finding) with { OrderByText = "K + 0", ColumnName = "K", Shape = "two-column-operands" },
            OwnSetup: true),
        new(
            new("parenthesized-monotone", Module("@r + S", "(N + 1)"), Statement),
            FunctionOfColumn,
            Differing: finding => ((VariableAccumulationOrderByExpressionFinding)finding) with { OrderByText = "(N + 1)", ColumnName = "N", Shape = "two-column-operands" },
            OwnSetup: true),
        new(
            new("isnull-of-not-null-column", Module("@r + S", "ISNULL(N, 0)"), Statement),
            FunctionOfColumn,
            Differing: finding => ((VariableAccumulationOrderByExpressionFinding)finding) with { OrderByText = "ISNULL(N, 0)", ColumnName = "N", Shape = "two-column-operands" },
            OwnSetup: true),
        new(
            new("positive-constant-multiply", Module("@r + S", "N * 2"), Statement),
            FunctionOfColumn,
            Differing: finding => ((VariableAccumulationOrderByExpressionFinding)finding) with { OrderByText = "N * 2", ColumnName = "N", Shape = "two-column-operands" },
            OwnSetup: true),
        new(
            new("safe-conversion-to-float", Module("@r + S", "CAST(N AS FLOAT)"), Statement),
            FunctionOfColumn,
            Differing: finding => ((VariableAccumulationOrderByExpressionFinding)finding) with { OrderByText = "CAST(N AS FLOAT)", ColumnName = "N", Shape = "two-column-operands" },
            OwnSetup: true),
    ];

    private static string Module(string assignment, string orderBy) =>
        Base + $"\nCREATE PROCEDURE dbo.P AS BEGIN DECLARE @r VARCHAR(100) = ''; SELECT @r = {assignment} FROM dbo.T ORDER BY {orderBy}; SELECT @r; END\nGO\n";
}
