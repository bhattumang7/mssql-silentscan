using SilentScan.Core.Predicates;
using SilentScan.Tests.Support;

namespace SilentScan.Tests.Predicates;

[Trait("Category", "Oracle")]
[Trait("Rule", FindingRuleIds.ControlFlowRiskBulkInsertSkipsConstraintsRuleId)]
public sealed class BulkInsertSkipsConstraintsPairedOracleTests : RuleOracle
{
    private const string CheckTable = "load-into-a-table-with-a-check-constraint";
    private const string ForeignKeyTable = "load-into-a-table-with-a-foreign-key";

    private const string Statement = "EXEC dbo.P;";

    protected override IReadOnlyList<Func<IFinding, IFinding>> ClaimMutations { get; } =
    [
        finding => ((ControlFlowRiskFinding)finding) with { SourcePath = "dbo.Other" },
        finding => ((ControlFlowRiskFinding)finding) with { RewritableFragmentText = "NeverWritten()" },
    ];

    protected override IReadOnlyList<OracleCase> FiringCases { get; } =
    [
        new(CheckTable, Module("BULK INSERT dbo.Checked FROM '/etc/hostname'", "Checked"), Statement),
        new(ForeignKeyTable, Module("BULK INSERT dbo.Child FROM '/etc/hostname'", "Child"), Statement),
    ];

    protected override IReadOnlyList<SilentCase> SilentCases { get; } =
    [
        new(new("check-constraints-given", Module("BULK INSERT dbo.Checked FROM '/etc/hostname' WITH (CHECK_CONSTRAINTS)", "Checked"), Statement), CheckTable, OwnSetup: true),
        new(new("table-without-a-constraint", Module("BULK INSERT dbo.Plain FROM '/etc/hostname'", "Plain"), Statement), CheckTable, OwnSetup: true),
        new(new("disabled-constraint", Module("BULK INSERT dbo.Unchecked FROM '/etc/hostname'", "Unchecked"), Statement), CheckTable, OwnSetup: true),
    ];

    private static string Module(string load, string table) =>
        "CREATE TABLE dbo.Parent (Id VARCHAR(200) NOT NULL PRIMARY KEY);\n"
        + "CREATE TABLE dbo.Checked (Line VARCHAR(200) NOT NULL CONSTRAINT CK_Checked CHECK (Line = 'never'));\n"
        + "CREATE TABLE dbo.Child (Line VARCHAR(200) NOT NULL CONSTRAINT FK_Child REFERENCES dbo.Parent (Id));\n"
        + "CREATE TABLE dbo.Plain (Line VARCHAR(200) NOT NULL);\n"
        + "CREATE TABLE dbo.Unchecked (Line VARCHAR(200) NOT NULL CONSTRAINT CK_Unchecked CHECK (Line = 'never'));\n"
        + "ALTER TABLE dbo.Unchecked NOCHECK CONSTRAINT CK_Unchecked;\nGO\n"
        + $"CREATE PROCEDURE dbo.P AS BEGIN\nBEGIN TRY\n{load};\nEND TRY\nBEGIN CATCH\nEND CATCH\nSELECT COUNT(*) FROM dbo.{table};\nEND\nGO\n";
}
