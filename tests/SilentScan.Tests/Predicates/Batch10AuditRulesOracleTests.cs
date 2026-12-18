using Microsoft.Data.SqlClient;
using SilentScan.Core.Rules;
using SilentScan.Tests.Support;

namespace SilentScan.Tests.Predicates;

[Trait("Category", "Oracle")]
[Trait("Rule", FindingRuleIds.ControlFlowRiskProcOutputKeywordOmittedRuleId)]
[Trait("Rule", FindingRuleIds.ControlFlowRiskColumnsUpdatedIntegerConversionRuleId)]
[Trait("Rule", FindingRuleIds.ControlFlowRiskCryptoFunctionNullOverwritesColumnRuleId)]
[Trait("Rule", FindingRuleIds.ControlFlowRiskPermissionAllIsNotEveryPermissionRuleId)]
[Trait("Rule", FindingRuleIds.ControlFlowRiskSequenceCacheOneBecomesNoCacheRuleId)]
[Trait("Rule", FindingRuleIds.ControlFlowRiskPartitioningDdlWarningRuleId)]
public sealed class Batch10AuditRulesOracleTests : OracleTestFixture
{
    protected override string Ddl => """
        CREATE PROCEDURE dbo.p_out @o INT OUTPUT AS SET @o = 42;
        CREATE TABLE dbo.Wide (a INT, b INT, c INT, d INT, e INT, f INT, g INT, h INT, i INT, j INT);
        CREATE TABLE dbo.Cards (Id INT NOT NULL, Enc VARBINARY(100) NULL);
        CREATE TABLE dbo.Sw (a INT);
        CREATE TABLE dbo.Sw2 (a INT);
        """;

    [Fact]
    public async Task OmittedOutputKeyword_LeavesTheCallersVariableUnchanged()
    {
        Assert.Equal(1, await ScalarAsync<int>("DECLARE @v INT = 1; EXEC dbo.p_out @v; SELECT @v;"));
        Assert.Equal(42, await ScalarAsync<int>("DECLARE @v INT = 1; EXEC dbo.p_out @v OUTPUT; SELECT @v;"));
        Assert.Equal(1, await ScalarAsync<int>("DECLARE @x INT = 1; EXEC sp_executesql N'SET @o = 42', N'@o INT OUTPUT', @o = @x; SELECT @x;"));
    }

    [Fact]
    public async Task ColumnsUpdated_ReadAsInteger_TestsTheWrongColumnOnAWideTable()
    {
        await ExecuteAsync("CREATE TABLE dbo.CuLog (BitOne INT, AsInt INT);");
        await ExecuteAsync("""
            CREATE TRIGGER dbo.tr_wide ON dbo.Wide AFTER INSERT, UPDATE AS
            BEGIN
                INSERT dbo.CuLog SELECT CASE WHEN (COLUMNS_UPDATED() & 1) > 0 THEN 1 ELSE 0 END, CAST(COLUMNS_UPDATED() AS INT);
            END;
            """);
        await ExecuteAsync("INSERT dbo.Wide (a) VALUES (1);");
        await ExecuteAsync("UPDATE dbo.Wide SET a = 2;");

        Assert.Equal(1, await ScalarAsync<int>("SELECT COUNT(*) FROM dbo.CuLog WHERE AsInt = 256 AND BitOne = 0;"));
    }

    [Fact]
    public async Task EncryptByKeyWithoutAnOpenKey_OverwritesTheColumnWithNull()
    {
        await ExecuteAsync("INSERT dbo.Cards VALUES (1, 0x01);");
        await ExecuteAsync("UPDATE dbo.Cards SET Enc = ENCRYPTBYKEY(KEY_GUID('no_such_key'), N'x');");
        Assert.Equal(1, await ScalarAsync<int>("SELECT COUNT(*) FROM dbo.Cards WHERE Enc IS NULL;"));
    }

    [Fact]
    public async Task GrantAll_DoesNotGrantAlter()
    {
        await ExecuteAsync("CREATE USER u10 WITHOUT LOGIN;");
        await ExecuteAsync("GRANT ALL ON OBJECT::dbo.Cards TO u10;");
        Assert.Equal(0, await ScalarAsync<int>("EXECUTE AS USER = 'u10'; SELECT CAST(HAS_PERMS_BY_NAME('dbo.Cards', 'OBJECT', 'ALTER') AS INT);"));
        Assert.Equal(1, await ScalarAsync<int>("EXECUTE AS USER = 'u10'; SELECT CAST(HAS_PERMS_BY_NAME('dbo.Cards', 'OBJECT', 'SELECT') AS INT);"));
    }

    [Fact]
    public async Task SequenceCacheOne_And_SwitchPartitionOnUnpartitionedTable_RaiseOnlyWarnings()
    {
        var messages = new List<string>();
        await using var connection = await OpenConnectionAsync();
        connection.InfoMessage += (_, e) => messages.Add(e.Message);
        await ExecuteAsync(connection, "CREATE SEQUENCE dbo.s10 AS INT CACHE 1;");
        await ExecuteAsync(connection, "ALTER TABLE dbo.Sw SWITCH PARTITION 1 TO dbo.Sw2;");

        Assert.Contains(messages, m => m.Contains("NO CACHE", StringComparison.Ordinal));
        Assert.Contains(messages, m => m.Contains("is not partitioned", StringComparison.Ordinal));
    }
}
