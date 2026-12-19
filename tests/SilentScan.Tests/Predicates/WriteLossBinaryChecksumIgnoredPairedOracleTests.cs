using SilentScan.Core.Predicates;
using SilentScan.Tests.Support;

namespace SilentScan.Tests.Predicates;

[Trait("Category", "Oracle")]
[Trait("Rule", FindingRuleIds.WriteLossBinaryChecksumIgnoredRuleId)]
public sealed class WriteLossBinaryChecksumIgnoredPairedOracleTests : RuleOracle
{
    private const string Firing = "xml-argument-of-binary-checksum";

    protected override IReadOnlyList<Func<IFinding, IFinding>> ClaimMutations { get; } =
    [
        finding => ((WriteLossFinding)finding) with { ColumnName = "@other" },
        finding => ((WriteLossFinding)finding) with { SourcePath = "dbo.Other" },
    ];

    protected override IReadOnlyList<OracleCase> FiringCases { get; } =
    [
        new(Firing, Module("XML", "N'<a/>'"), "EXEC dbo.P;"),
        new("text-argument-of-binary-checksum", Module("TEXT", "'abc'"), "EXEC dbo.P;"),
        new("image-argument-of-binary-checksum", Module("IMAGE", "0x01"), "EXEC dbo.P;"),
    ];

    protected override IReadOnlyList<SilentCase> SilentCases { get; } =
    [
        new(new("comparable-argument-of-binary-checksum", Module("NVARCHAR(50)", "N'abc'"), "EXEC dbo.P;"), Firing, OwnSetup: true),
    ];

    private static string Module(string type, string value) =>
        $"CREATE TABLE dbo.T (Id INT NOT NULL, V {type} NOT NULL);\nINSERT INTO dbo.T VALUES (1, {value});\nGO\nCREATE PROCEDURE dbo.P AS BEGIN SELECT BINARY_CHECKSUM(Id, V) AS R FROM dbo.T; END\nGO\n";
}
