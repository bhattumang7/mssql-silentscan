using System.Text.RegularExpressions;
using Microsoft.Data.SqlClient;
using SilentScan.Core.Predicates;
using SilentScan.Core.Rules;

namespace SilentScan.Verify.Oracle;

public sealed class ModuleIgnoredSetOptionVerifier : RuleVerifier<ModuleIgnoredSetOptionFinding>
{
    public override string RuleId => FindingRuleIds.ModuleIgnoredSetOptionRuleId;

    protected override Perturbation Describe(ModuleIgnoredSetOptionFinding finding)
    {
        var option = finding.OptionName == "ANSI_NULLS" ? "ANSI_NULLS" : "QUOTED_IDENTIFIER";
        var createSetting = true;
        return new Perturbation(
            [],
            Difference.ResultChanged,
            async (connection, transaction, cancellationToken) =>
            {
                var (definition, created) = await ReadModuleAsync(connection, transaction, finding.ModuleName, option, cancellationToken);
                createSetting = created;
                var written = Regex.Match(definition, $@"\bSET\s+{option}\s+(ON|OFF)\b", RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));
                var honored = written.Success && string.Equals(written.Groups[1].Value, "ON", StringComparison.OrdinalIgnoreCase);
                return await RecreateAsync(connection, transaction, finding.ModuleName, option, written.Success ? honored : created, cancellationToken);
            },
            (connection, transaction, cancellationToken) => RecreateAsync(connection, transaction, finding.ModuleName, option, createSetting, cancellationToken),
            static _ => false);
    }

    private static async Task<(string Definition, bool CreateSetting)> ReadModuleAsync(
        SqlConnection connection, SqlTransaction transaction, string module, string option, CancellationToken cancellationToken)
    {
        var column = option == "ANSI_NULLS" ? "uses_ansi_nulls" : "uses_quoted_identifier";
        await using var command = new SqlCommand($"SELECT definition, {column} FROM sys.sql_modules WHERE object_id = OBJECT_ID(@module);", connection, transaction);
        command.Parameters.AddWithValue("@module", module);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        return await reader.ReadAsync(cancellationToken) ? (reader.GetString(0), reader.GetBoolean(1)) : (string.Empty, true);
    }

    private static async Task<int> RecreateAsync(
        SqlConnection connection, SqlTransaction transaction, string module, string option, bool on, CancellationToken cancellationToken)
    {
        var sql = $"""
            SET {option} {(on ? "ON" : "OFF")};
            DECLARE @definition nvarchar(max) = OBJECT_DEFINITION(OBJECT_ID(@module));
            SET @definition = STUFF(@definition, PATINDEX(N'%CREATE%', @definition), 6, N'ALTER');
            EXEC sys.sp_executesql @definition;
            """;
        await using var command = new SqlCommand(sql, connection, transaction);
        command.Parameters.AddWithValue("@module", module);
        await command.ExecuteNonQueryAsync(cancellationToken);
        return 1;
    }
}
