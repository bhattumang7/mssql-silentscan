using SilentScan.Core.Predicates;
using SilentScan.Tests.Support;

namespace SilentScan.Tests.Predicates;

[Trait("Category", "Oracle")]
[Trait("Rule", FindingRuleIds.ControlFlowRiskNonDeterministicOperandCopiedRuleId)]
public sealed class NonDeterministicOperandCopiedPairedOracleTests : RuleOracle
{
    private const string InList = "in-list-over-a-random-operand";

    private const string Statement = "EXEC dbo.P;";

    private const string Random = "ABS(CHECKSUM(NEWID(), I)) % 3";

    protected override IReadOnlyList<Func<IFinding, IFinding>> ClaimMutations { get; } =
    [
        finding => ((ControlFlowRiskFinding)finding) with { SourcePath = "dbo.Other" },
        finding => ((ControlFlowRiskFinding)finding) with { RewritableFragmentText = "I IN (7, 8)" },
    ];

    protected override IReadOnlyList<OracleCase> FiringCases { get; } =
    [
        new(InList, Module($"{Random} IN (0, 1)", 3670, "once", "copied"), Statement),
        new("not-in-list-over-a-random-operand", Module($"{Random} NOT IN (0, 1)", 2333, "copied", "once"), Statement),
        new("between-over-a-random-operand", Module($"{Random} BETWEEN 1 AND 1", 2333, "copied", "once"), Statement),
        new("nullif-over-a-random-operand", Module($"NULLIF({Random}, 0) = 0", 200, "copied", "once"), Statement),
    ];

    protected override IReadOnlyList<SilentCase> SilentCases { get; } =
    [
        new(new("in-list-over-a-deterministic-operand", Module("I % 3 IN (0, 1)", 3670, "once", "copied"), Statement), InList, OwnSetup: true),
        new(new("in-list-over-a-column-computed-once", ColumnModule(), Statement), InList, OwnSetup: true),
        new(new("nullif-over-a-deterministic-operand", Module("NULLIF(I % 3, 0) = 0", 200, "copied", "once"), Statement), InList, OwnSetup: true),
        new(new("equality-over-a-random-operand", Module($"{Random} = 1", 1500, "once", "copied"), Statement), InList, OwnSetup: true),
    ];

    private static string Module(string predicate, int threshold, string above, string below) =>
        Table() + $"CREATE PROCEDURE dbo.P AS BEGIN\nSELECT CASE WHEN COUNT(*) > {threshold} THEN '{above}' ELSE '{below}' END AS V FROM dbo.T WHERE {predicate};\nEND\nGO\n";

    private static string ColumnModule() =>
        Table() + "CREATE PROCEDURE dbo.P AS BEGIN\nSELECT CASE WHEN COUNT(*) > 3670 THEN 'once' ELSE 'copied' END AS V FROM (SELECT ABS(CHECKSUM(NEWID(), I)) % 3 AS R FROM dbo.T) AS q WHERE q.R IN (0, 1);\nEND\nGO\n";

    private static string Table() =>
        "CREATE TABLE dbo.T (I INT NOT NULL);\nGO\n"
        + "INSERT INTO dbo.T (I) SELECT TOP (6000) ROW_NUMBER() OVER (ORDER BY (SELECT 1)) FROM sys.all_columns AS a CROSS JOIN sys.all_columns AS b;\nGO\n";
}
