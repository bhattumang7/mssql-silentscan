using System.Text.RegularExpressions;
using Microsoft.Data.SqlClient;
using SilentScan.Core.Predicates;
using SilentScan.Core.Rules;

namespace SilentScan.Verify.Oracle;

public sealed class TablockInsertBlockedVerifier : RuleVerifier<ForcedSerialFinding>
{
    private const string Hint = " OPTION (USE HINT('ENABLE_PARALLEL_PLAN_PREFERENCE'));";

    public override string RuleId => FindingRuleIds.ForcedSerialTablockInsertBlockedRuleId;

    protected override Perturbation Describe(ForcedSerialFinding finding)
    {
        var table = finding.DetailText ?? string.Empty;
        if (table.StartsWith('#'))
        {
            return DescribeTempTable(finding.SourcePath, table);
        }

        bool Names(string statement) => statement.Replace("[", string.Empty, StringComparison.Ordinal).Replace("]", string.Empty, StringComparison.Ordinal).Contains(table, StringComparison.OrdinalIgnoreCase);
        var tail = VerifierRegex.Create(@"\s*;?\s*$", RegexOptions.None);
        string? Prefer(string statement) => !Names(statement) ? null : tail.Replace(statement, Hint, 1);
        return new Perturbation(
            [],
            Difference.PlanChanged,
            static (_, _, _) => Task.FromResult(0),
            (connection, transaction, cancellationToken) => RemoveBlockersAsync(connection, transaction, table, cancellationToken),
            static _ => false,
            baselineStatement: Prefer,
            options: new PerturbationOptions(AppliedStatement: statement => Prefer(ReadFromCopy(statement, table)), Claim: PlanClaims.InsertGainedParallelZone()));
    }

    private static Perturbation DescribeTempTable(string module, string table)
    {
        var name = Regex.Escape(table) + @"(?![\w@$#])";
        var separate = VerifierRegex.Create(@"\bCREATE\s+(?:UNIQUE\s+)?(?:NONCLUSTERED\s+)?INDEX\s+\S+\s+ON\s+" + name + @"\s*\([^)]*\)\s*;?", RegexOptions.IgnoreCase);
        var inline = VerifierRegex.Create(@"(\bCREATE\s+TABLE\s+" + name + @"[^;]*?),\s*INDEX\s+\S+(?:\s+NONCLUSTERED)?\s*\([^)]*\)", RegexOptions.IgnoreCase);
        var selfRead = VerifierRegex.Create(@"(?<insert>\bINSERT\s+(?:INTO\s+)?" + name + @"\s*WITH\b[^;]*?\b(?:FROM|JOIN)\s+)" + name, RegexOptions.IgnoreCase);
        var copy = table + "_Copy";
        return new Perturbation(
            [],
            Difference.PlanChanged,
            static (_, _, _) => Task.FromResult(0),
            (connection, transaction, cancellationToken) => ModuleRecompiler.RecompileAsync(
                connection, transaction, module, string.Empty,
                definition => selfRead.Replace(
                    inline.Replace(separate.Replace(definition, string.Empty), "$1"), $"SELECT * INTO {copy} FROM {table}; ${{insert}}{copy}"), cancellationToken),
            static _ => false,
            options: new PerturbationOptions(
                PlanCompiledInModule: true,
                JudgedStatement: statement => statement.TrimStart().StartsWith("INSERT", StringComparison.OrdinalIgnoreCase) && statement.Contains(table, StringComparison.OrdinalIgnoreCase),
                Claim: PlanClaims.InsertGainedParallelZone()));
    }

    private static string ReadFromCopy(string statement, string table)
    {
        var name = string.Join(@"\.", table.Split('.').Select(part => @"\[?" + Regex.Escape(part) + @"\]?"));
        var source = VerifierRegex.Create(@"(\b(?:FROM|JOIN)\s+)" + name + @"(?!\w)", RegexOptions.IgnoreCase);
        return source.Replace(statement, "$1" + table + "_Copy");
    }

    private static async Task<int> RemoveBlockersAsync(
        SqlConnection connection, SqlTransaction transaction, string table, CancellationToken cancellationToken)
    {
        await using var command = new SqlCommand(
            """
            DECLARE @sql nvarchar(max) = N'';
            IF EXISTS (SELECT 1 FROM sys.tables WHERE object_id = OBJECT_ID(@table) AND ledger_type <> 0)
            BEGIN
                DECLARE @renamed sysname = OBJECT_NAME(OBJECT_ID(@table)) + N'_' + REPLACE(CONVERT(nvarchar(36), NEWID()), N'-', N'');
                EXEC sys.sp_rename @table, @renamed;
                SET @sql += N'SELECT * INTO ' + @table + N' FROM ' + QUOTENAME(OBJECT_SCHEMA_NAME(OBJECT_ID(PARSENAME(@table, 2) + N'.' + @renamed))) + N'.' + QUOTENAME(@renamed) + N' WHERE 1 = 0;';
            END;
            SELECT @sql += N'ALTER INDEX ' + QUOTENAME(i.name) + N' ON ' + @table + N' DISABLE;'
            FROM sys.indexes AS i WHERE i.object_id = OBJECT_ID(@table) AND i.type IN (2, 6) AND i.is_disabled = 0;
            SELECT @sql += N'DISABLE TRIGGER ALL ON ' + @table + N';'
            WHERE EXISTS (SELECT 1 FROM sys.triggers AS t WHERE t.parent_id = OBJECT_ID(@table) AND t.is_disabled = 0);
            IF OBJECT_ID(@table + N'_Copy') IS NULL
                SET @sql += N'SELECT * INTO ' + @table + N'_Copy FROM ' + @table + N';';
            EXEC sys.sp_executesql @sql;
            SELECT LEN(@sql);
            """, connection, transaction);
        command.Parameters.AddWithValue("@table", table);
        return (int)Convert.ToInt64(await command.ExecuteScalarAsync(cancellationToken), System.Globalization.CultureInfo.InvariantCulture);
    }
}
