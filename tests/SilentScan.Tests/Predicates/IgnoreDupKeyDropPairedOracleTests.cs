using SilentScan.Core.Predicates;
using SilentScan.Tests.Support;

namespace SilentScan.Tests.Predicates;

[Trait("Category", "Oracle")]
[Trait("Rule", FindingRuleIds.QueryAntiPatternMultiRowInsertIgnoreDupKeyDropRuleId)]
public sealed class IgnoreDupKeyDropPairedOracleTests : RuleOracle
{
    private const string Setup = """
        CREATE TABLE dbo.Keyed (K INT NOT NULL);
        GO
        CREATE UNIQUE INDEX IX_Keyed ON dbo.Keyed (K) WITH (IGNORE_DUP_KEY = ON);
        GO
        CREATE TABLE dbo.Strict (K INT NOT NULL);
        GO
        CREATE UNIQUE INDEX IX_Strict ON dbo.Strict (K);
        GO
        """;

    private const string MultiRow = "multi-row-insert-with-duplicate";

    private static IFinding OnStrictTable(IFinding finding) =>
        ((QueryAntiPatternFinding)finding) with { TableQualifiedName = "dbo.Strict", IndexName = "IX_Strict" };

    private static IFinding OnMissingIndex(IFinding finding) =>
        ((QueryAntiPatternFinding)finding) with { IndexName = "IX_Missing" };

    private static IFinding OnOtherTable(IFinding finding) =>
        ((QueryAntiPatternFinding)finding) with { TableQualifiedName = "dbo.Other" };

    protected override IReadOnlyList<Func<IFinding, IFinding>> ClaimMutations { get; } = [OnMissingIndex, OnOtherTable];

    private const string SourceWithDuplicate = Setup + "\n" + """
        CREATE TABLE dbo.Src (K INT NOT NULL);
        GO
        INSERT INTO dbo.Src (K) VALUES (1), (1), (2);
        GO
        """;

    private const string SourceWithoutDuplicate = Setup + "\n" + """
        CREATE TABLE dbo.Src (K INT NOT NULL);
        GO
        INSERT INTO dbo.Src (K) VALUES (1), (2);
        GO
        """;

    private const string ExecSource = Setup + "\n" + """
        CREATE PROCEDURE dbo.Keys AS SELECT K FROM (VALUES (1), (1), (2)) AS v(K);
        GO
        """;

    protected override IReadOnlyList<OracleCase> FiringCases { get; } =
    [
        new(MultiRow, Setup, "INSERT INTO dbo.Keyed (K) VALUES (1), (1), (2);"),
        new("insert-select-with-duplicate", SourceWithDuplicate, "INSERT INTO dbo.Keyed (K) SELECT K FROM dbo.Src;"),
        new("insert-exec-with-duplicate", ExecSource, "INSERT INTO dbo.Keyed (K) EXEC dbo.Keys;"),
    ];

    protected override IReadOnlyList<SilentCase> SilentCases { get; } =
    [
        new(new("insert-select-excluding-existing-keys", SourceWithoutDuplicate, "INSERT INTO dbo.Keyed (K) SELECT s.K FROM dbo.Src AS s WHERE NOT EXISTS (SELECT 1 FROM dbo.Keyed AS k WHERE k.K = s.K);"), MultiRow, OwnSetup: true),
        new(new("insert-select-with-output", SourceWithoutDuplicate, "INSERT INTO dbo.Keyed (K) OUTPUT inserted.K SELECT K FROM dbo.Src;"), MultiRow, OwnSetup: true),
        new(new("insert-select-of-one-literal-row", Setup, "INSERT INTO dbo.Keyed (K) SELECT 1;"), MultiRow),
        new(new("single-row-insert", Setup, "INSERT INTO dbo.Keyed (K) VALUES (1);"), MultiRow),
        new(new("index-without-ignore-dup-key", Setup, "INSERT INTO dbo.Strict (K) VALUES (1), (1), (2);"), MultiRow, OnStrictTable),
    ];
}
