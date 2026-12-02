using SilentScan.Core.Predicates;
using SilentScan.Tests.Support;

namespace SilentScan.Tests.Predicates;

[Trait("Category", "Oracle")]
[Trait("Rule", FindingRuleIds.WriteLossTryConversionRoundAbortRuleId)]
public sealed class WriteLossTryConversionRoundAbortPairedOracleTests : RuleOracle
{
    private const string Firing = "fewer-places-under-roundabort";

    private const string On = "SET NUMERIC_ROUNDABORT ON; ";

    protected override IReadOnlyList<Func<IFinding, IFinding>> ClaimMutations { get; } =
    [
        finding => ((WriteLossFinding)finding) with { ColumnName = "Other" },
        finding => ((WriteLossFinding)finding) with { SourcePath = "dbo.Other" },
    ];

    protected override IReadOnlyList<OracleCase> FiringCases { get; } =
    [
        new(Firing, Module(On, "TRY_CAST(Amount AS DECIMAL(19, 2))"), "EXEC dbo.P;"),
    ];

    protected override IReadOnlyList<SilentCase> SilentCases { get; } =
    [
        new(new("same-places-under-roundabort", Module(On, "TRY_CAST(Amount AS DECIMAL(19, 4))"), "EXEC dbo.P;"), Firing, OwnSetup: true),
        new(new("fewer-places-with-the-setting-off", Module(string.Empty, "TRY_CONVERT(DECIMAL(19, 2), Amount)"), "EXEC dbo.P;"), Firing, OwnSetup: true),
    ];

    private static string Module(string setting, string conversion) =>
        "CREATE TABLE dbo.Payment (Amount MONEY NOT NULL);\nGO\nINSERT INTO dbo.Payment (Amount) VALUES (0), (1.5);\nGO\n"
        + $"CREATE PROCEDURE dbo.P AS BEGIN {setting}SELECT {conversion} AS V FROM dbo.Payment; END\nGO\n";
}
