using SilentScan.Core.Predicates;
using SilentScan.Tests.Support;

namespace SilentScan.Tests.Predicates;

[Trait("Category", "Oracle")]
[Trait("Rule", FindingRuleIds.ControlFlowRiskCaseChangeUtf8ExpansionEmptiesRuleId)]
public sealed class CaseChangeUtf8ExpansionEmptiesPairedOracleTests : RuleOracle
{
    private const string WideLower = "lower-of-a-wide-utf8-column";

    private const string Statement = "EXEC dbo.P;";

    private const string Latin = "Latin1_General_100_CI_AS_SC_UTF8";

    protected override IReadOnlyList<Func<IFinding, IFinding>> ClaimMutations { get; } =
    [
        finding => ((ControlFlowRiskFinding)finding) with { SourcePath = "dbo.Other" },
        finding => ((ControlFlowRiskFinding)finding) with { RewritableFragmentText = "LOWER(Never)" },
    ];

    protected override IReadOnlyList<OracleCase> FiringCases { get; } =
    [
        new(WideLower, Module("LOWER(S)", "VARCHAR(8000)", Latin, "NCHAR(570)", 4000), Statement),
        new("upper-of-a-wide-utf8-column", Module("UPPER(S)", "VARCHAR(8000)", Latin, "NCHAR(619)", 4000), Statement),
        new("lower-of-a-turkish-utf8-column", Module("LOWER(S)", "VARCHAR(5000)", "Turkish_100_CI_AS_SC_UTF8", "N'I'", 4001), Statement),
    ];

    protected override IReadOnlyList<SilentCase> SilentCases { get; } =
    [
        new(new("lower-of-a-utf8-column-that-cannot-expand-past-the-limit", Module("LOWER(S)", "VARCHAR(5333)", Latin, "NCHAR(570)", 2666), Statement), WideLower, OwnSetup: true),
        new(new("lower-of-a-wide-max-column", Module("LOWER(S)", "VARCHAR(MAX)", Latin, "NCHAR(570)", 4000), Statement), WideLower, OwnSetup: true),
        new(new("lower-of-a-wide-non-utf8-column", Module("LOWER(S)", "VARCHAR(8000)", "Latin1_General_100_CI_AS", "N'I'", 8000), Statement), WideLower, OwnSetup: true),
    ];

    private static string Module(string expression, string type, string collation, string character, int count) =>
        $"CREATE TABLE dbo.T (S {type} COLLATE {collation} NOT NULL);\nGO\n"
        + $"INSERT INTO dbo.T (S) SELECT REPLICATE(CAST({character} COLLATE {collation} AS VARCHAR(MAX)), {count});\nGO\n"
        + $"CREATE PROCEDURE dbo.P AS BEGIN\nSELECT {expression} AS V FROM dbo.T;\nEND\nGO\n";
}
