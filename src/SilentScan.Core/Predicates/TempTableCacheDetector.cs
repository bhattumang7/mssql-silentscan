using Microsoft.SqlServer.TransactSql.ScriptDom;

namespace SilentScan.Core.Predicates;

internal static class TempTableCacheDetector
{
    public static IEnumerable<(TSqlStatement Second, string Name)> Detect(StatementList body)
    {
        var tables = new Dictionary<string, List<TSqlStatement>>(StringComparer.OrdinalIgnoreCase);
        foreach (var statement in Unconditional(body.Statements))
        {
            if (statement is CreateTableStatement create)
            {
                var name = create.SchemaObjectName.BaseIdentifier.Value;
                if (name.StartsWith('#') && !name.StartsWith("##", StringComparison.Ordinal))
                {
                    tables[name] = [create];
                }
            }
            else if (ChangedTable(statement) is { } changed && tables.TryGetValue(changed, out var statements))
            {
                statements.Add(statement);
            }
        }

        return tables
            .Where(table => table.Value.Count > 1)
            .Select(table => (table.Value[1], table.Key));
    }

    private static IEnumerable<TSqlStatement> Unconditional(IEnumerable<TSqlStatement> statements) =>
        statements.SelectMany(statement => statement switch
        {
            BeginEndBlockStatement block => Unconditional(block.StatementList.Statements),
            TryCatchStatement guarded => Unconditional(guarded.TryStatements.Statements),
            _ => [statement],
        });

    private static string? ChangedTable(TSqlStatement statement) => statement switch
    {
        CreateIndexStatement index => index.OnName.BaseIdentifier.Value,
        CreateXmlIndexStatement index => index.OnName.BaseIdentifier.Value,
        AlterTableStatement alter => alter.SchemaObjectName.BaseIdentifier.Value,
        _ => null,
    };
}
