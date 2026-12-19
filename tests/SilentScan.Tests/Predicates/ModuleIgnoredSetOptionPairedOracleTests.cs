using SilentScan.Core.Predicates;
using SilentScan.Tests.Support;

namespace SilentScan.Tests.Predicates;

[Trait("Category", "Oracle")]
[Trait("Rule", FindingRuleIds.ModuleIgnoredSetOptionRuleId)]
public sealed class ModuleIgnoredSetOptionPairedOracleTests : RuleOracle
{
    private const string Firing = "set-option-differs-from-module-create-setting";

    private const string Statement = "EXEC dbo.P;";

    private const string Table = "CREATE TABLE dbo.T (Id INT NOT NULL, V INT NULL);\nINSERT INTO dbo.T VALUES (1, NULL), (2, 10);\nGO\n";

    protected override IReadOnlyList<Func<IFinding, IFinding>> ClaimMutations { get; } =
    [
        finding => ((ModuleIgnoredSetOptionFinding)finding) with { ModuleName = "dbo.Other" },
    ];

    protected override IReadOnlyList<OracleCase> FiringCases { get; } =
    [
        new(Firing, Module("SET ANSI_NULLS OFF; SELECT COUNT(*) AS V FROM dbo.T WHERE V = NULL;"), Statement),
    ];

    protected override IReadOnlyList<SilentCase> SilentCases { get; } =
    [
        new(new("adhoc-or-matching-setting", Module("SET ANSI_NULLS ON; SELECT COUNT(*) AS V FROM dbo.T WHERE V = NULL;"), Statement), Firing, OwnSetup: true),
    ];

    private static string Module(string body) =>
        $"{Table}CREATE PROCEDURE dbo.P AS BEGIN\n{body}\nEND\nGO\n";
}
