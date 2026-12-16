using Microsoft.Data.SqlClient;
using Microsoft.SqlServer.TransactSql.ScriptDom;
using SilentScan.Core.Parsing;

namespace SilentScan.Verify.Catalog;

public static class LiveReadOnlyGuard
{
    public const int DefaultCommandTimeoutSeconds = 300;

    public static void AssertSelectOnly(string sql)
    {
        var statements = ParseSingleBatch(sql);
        var disallowed = statements.FirstOrDefault(s => s is not SelectStatement { Into: null });
        if (disallowed is not null)
        {
            throw new InvalidOperationException(
                $"Live scanning issues read-only SELECT queries only - refusing to execute a {disallowed.GetType().Name}.");
        }
    }

    public static void AssertDescribeFirstResultSetProbeOnly(string sql)
    {
        var statements = ParseSingleBatch(sql);
        var disallowed = statements.FirstOrDefault(s => s is not SelectStatement { Into: null }
            && s is not ExecuteStatement { ExecuteSpecification.ExecutableEntity: ExecutableProcedureReference });
        if (disallowed is not null)
        {
            throw new InvalidOperationException(
                "Describe-first-result-set probes accept only a bare SELECT or a bare named-procedure EXEC - " +
                $"refusing to describe a {disallowed.GetType().Name}.");
        }
    }

    private static IEnumerable<TSqlStatement> ParseSingleBatch(string sql)
    {
        var parseResult = SqlScriptParser.ParseText("live-query", sql);
        if (parseResult.HasErrors || parseResult.Fragment is not TSqlScript { Batches: var batches })
        {
            throw new InvalidOperationException($"Live query failed to parse as valid T-SQL: {sql}");
        }

        return batches.SelectMany(b => b.Statements);
    }

    public const string GlobalTraceStatusCommandText = "DBCC TRACESTATUS(-1) WITH NO_INFOMSGS;";

    public static SqlCommand CreateGlobalTraceStatusCommand(this SqlConnection connection)
    {
        var command = connection.CreateCommand();
        command.CommandText = GlobalTraceStatusCommandText;
        command.CommandTimeout = DefaultCommandTimeoutSeconds;
        return command;
    }

    public static SqlCommand CreateShowStatisticsDensityVectorCommand(
        this SqlConnection connection,
        string schemaName,
        string tableName,
        string statisticsName,
        int commandTimeoutSeconds = DefaultCommandTimeoutSeconds)
    {
        var command = connection.CreateCommand();
        command.CommandText = "DBCC SHOW_STATISTICS (@object, @statistics) WITH DENSITY_VECTOR, NO_INFOMSGS;";
        command.Parameters.AddWithValue("@object", $"{SilentScan.Core.Common.SqlIdentifier.Bracket(schemaName)}.{SilentScan.Core.Common.SqlIdentifier.Bracket(tableName)}");
        command.Parameters.AddWithValue("@statistics", statisticsName);
        command.CommandTimeout = commandTimeoutSeconds;
        return command;
    }

    public static SqlCommand CreateShowStatisticsStatsStreamCommand(
        this SqlConnection connection,
        string schemaName,
        string tableName,
        string statisticsName,
        int commandTimeoutSeconds = DefaultCommandTimeoutSeconds)
    {
        var command = connection.CreateCommand();
        command.CommandText = "DBCC SHOW_STATISTICS (@object, @statistics) WITH STATS_STREAM, NO_INFOMSGS;";
        command.Parameters.AddWithValue("@object", $"{SilentScan.Core.Common.SqlIdentifier.Bracket(schemaName)}.{SilentScan.Core.Common.SqlIdentifier.Bracket(tableName)}");
        command.Parameters.AddWithValue("@statistics", statisticsName);
        command.CommandTimeout = commandTimeoutSeconds;
        return command;
    }

    public static SqlCommand CreateReadOnlyCommand(
        this SqlConnection connection,
        string commandText,
        int commandTimeoutSeconds = DefaultCommandTimeoutSeconds)
    {
        AssertSelectOnly(commandText);
        var command = connection.CreateCommand();
        command.CommandText = commandText;
        command.CommandTimeout = commandTimeoutSeconds;
        return command;
    }
}
