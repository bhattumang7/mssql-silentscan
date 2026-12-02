using SilentScan.Core.Predicates;
using SilentScan.Tests.Support;
using SilentScan.Verify;

namespace SilentScan.Tests.Predicates;

[Trait("Category", "Oracle")]
[Trait("Rule", FindingRuleIds.UntrustedForeignKeyRuleId)]
public abstract class UntrustedForeignKeyEngineAgreementTests : OracleTestFixture
{
    private sealed record Case(string Table, string Setup, bool Untrusted, bool Disabled, bool JoinKept);

    private static readonly Case[] Cases =
    [
        new("C_Trusted", "ALTER TABLE dbo.C_Trusted ADD CONSTRAINT FK_C_Trusted FOREIGN KEY (K) REFERENCES dbo.P (K);", false, false, false),
        new("C_Unchecked", "ALTER TABLE dbo.C_Unchecked WITH NOCHECK ADD CONSTRAINT FK_C_Unchecked FOREIGN KEY (K) REFERENCES dbo.P (K);", true, false, true),
        new("C_Disabled", "ALTER TABLE dbo.C_Disabled ADD CONSTRAINT FK_C_Disabled FOREIGN KEY (K) REFERENCES dbo.P (K); ALTER TABLE dbo.C_Disabled NOCHECK CONSTRAINT FK_C_Disabled;", true, true, true),
        new("C_Replicated", "ALTER TABLE dbo.C_Replicated ADD CONSTRAINT FK_C_Replicated FOREIGN KEY (K) REFERENCES dbo.P (K) NOT FOR REPLICATION;", true, false, true),
        new("C_Rechecked", "ALTER TABLE dbo.C_Rechecked WITH NOCHECK ADD CONSTRAINT FK_C_Rechecked FOREIGN KEY (K) REFERENCES dbo.P (K); ALTER TABLE dbo.C_Rechecked WITH CHECK CHECK CONSTRAINT FK_C_Rechecked;", false, false, false),
        new("C_Temporal", TemporalSetup("C_Temporal", "ADD CONSTRAINT FK_C_Temporal FOREIGN KEY (K) REFERENCES dbo.P (K)"), false, false, false),
        new("C_TemporalUnchecked", TemporalSetup("C_TemporalUnchecked", "WITH NOCHECK ADD CONSTRAINT FK_C_TemporalUnchecked FOREIGN KEY (K) REFERENCES dbo.P (K)"), true, false, true),
    ];

    private static string TemporalSetup(string table, string foreignKey) =>
        $"ALTER TABLE dbo.{table} ADD ValidFrom DATETIME2 GENERATED ALWAYS AS ROW START HIDDEN NOT NULL DEFAULT SYSUTCDATETIME(), ValidTo DATETIME2 GENERATED ALWAYS AS ROW END HIDDEN NOT NULL DEFAULT CONVERT(DATETIME2, '9999-12-31 23:59:59.9999999'), PERIOD FOR SYSTEM_TIME (ValidFrom, ValidTo);\nALTER TABLE dbo.{table} SET (SYSTEM_VERSIONING = ON (HISTORY_TABLE = dbo.{table}_History));\nALTER TABLE dbo.{table} {foreignKey};";

    protected override string Ddl => FullDdl;

    private static string FullDdl =>
        "CREATE TABLE dbo.P (K INT NOT NULL PRIMARY KEY);\nGO\n"
        + string.Concat(Cases.Select(c => $"CREATE TABLE dbo.{c.Table} (Id INT NOT NULL PRIMARY KEY, K INT NOT NULL);\nGO\n{c.Setup}\nGO\n"));

    public static TheoryData<string> CaseNames() => [.. Cases.Select(c => c.Table)];

    [Theory]
    [MemberData(nameof(CaseNames))]
    public async Task ScannerReportsTheKeyExactlyWhereTheEngineKeepsTheJoinToTheParent(string table)
    {
        var match = Cases.Single(c => c.Table == table);
        var untrusted = await ScalarAsync<int>($"SELECT CAST(is_not_trusted AS INT) FROM sys.foreign_keys WHERE parent_object_id = OBJECT_ID(N'dbo.{table}');");
        var disabled = await ScalarAsync<int>($"SELECT CAST(is_disabled AS INT) FROM sys.foreign_keys WHERE parent_object_id = OBJECT_ID(N'dbo.{table}');");
        var plan = await PlanInSessionAsync(string.Empty, $"SELECT c.Id FROM dbo.{table} AS c JOIN dbo.P AS p ON p.K = c.K;");
        var readsParent = plan.Descendants().Any(e => e.Name.LocalName == "Object" && (string?)e.Attribute("Table") == "[P]");

        var report = await EngineAuthoritativeScan.ScanOnAsync(FullDdl, Options, null);
        var flagged = report.FindingsByRuleId.Values.SelectMany(findings => findings).OfType<UntrustedConstraintFinding>()
            .Any(f => f.Kind == UntrustedConstraintFindingKind.ForeignKey && f.TableQualifiedName == $"dbo.{table}");

        Assert.Equal(match.Untrusted, untrusted == 1);
        Assert.Equal(match.Disabled, disabled == 1);
        Assert.Equal(match.JoinKept, readsParent);
        Assert.Equal(match.Untrusted && !match.Disabled, flagged);
    }
}

public sealed class UntrustedForeignKeyOnDockerTests : UntrustedForeignKeyEngineAgreementTests
{
}

public sealed class UntrustedForeignKeyOnLatestTests : UntrustedForeignKeyEngineAgreementTests
{
    protected override SqlServerOptions Options => SqlServerOptions.LocalDockerLatest;
}
