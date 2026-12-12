using Microsoft.SqlServer.TransactSql.ScriptDom;
using SilentScan.Core.Parsing;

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
            else
            {
                RecordChangedTable(statement, tables);
            }
        }

        return tables
            .Where(table => table.Value.Count > 1)
            .Select(table => (table.Value[1], table.Key));
    }

    private static void RecordChangedTable(TSqlStatement statement, Dictionary<string, List<TSqlStatement>> tables)
    {
        foreach (var changed in ConstantExecStatements(statement).Prepend(statement).SelectMany(ChangedTables))
        {
            if (tables.TryGetValue(changed, out var statements))
            {
                statements.Add(statement);
            }
        }
    }

    private static IEnumerable<TSqlStatement> Unconditional(IEnumerable<TSqlStatement> statements) =>
        statements.SelectMany(statement => statement switch
        {
            BeginEndBlockStatement block => Unconditional(block.StatementList.Statements),
            TryCatchStatement guarded => Unconditional(guarded.TryStatements.Statements),
            _ => [statement],
        });

    private static IEnumerable<TSqlStatement> ConstantExecStatements(TSqlStatement statement) =>
        statement is ExecuteStatement { ExecuteSpecification.ExecutableEntity: ExecutableStringList { Strings: [StringLiteral text] } }
        && SqlScriptParser.ParseText("exec", text.Value) is { Errors.Count: 0, Fragment: TSqlScript script }
            ? Unconditional(script.Batches.SelectMany(batch => batch.Statements))
            : [];

    private static IEnumerable<string> ChangedTables(TSqlStatement statement) => statement switch
    {
        CreateIndexStatement index => [index.OnName.BaseIdentifier.Value],
        CreateXmlIndexStatement index => [index.OnName.BaseIdentifier.Value],
        AlterTableStatement alter => [alter.SchemaObjectName.BaseIdentifier.Value],
        AlterIndexStatement { OnName.BaseIdentifier.Value: var name } => [name],
        CreateStatisticsStatement { OnName.BaseIdentifier.Value: var name } => [name],
        DropIndexStatement drop => drop.DropIndexClauses
            .OfType<DropIndexClause>()
            .Select(c => c.Object?.BaseIdentifier.Value)
            .OfType<string>(),
        DropStatisticsStatement drop => drop.Objects
            .Select(o => o.SchemaIdentifier?.Value ?? o.BaseIdentifier?.Value)
            .OfType<string>(),
        _ => [],
    };
}
