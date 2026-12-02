using Microsoft.SqlServer.TransactSql.ScriptDom;

namespace SilentScan.Core.Common;

internal static class ScalarStatementSetting
{
    public static Dictionary<TSqlFragment, bool> Resolve(TSqlFragment fragment, IReadOnlyDictionary<TSqlStatement, bool> byStatement)
    {
        var collector = new Collector(byStatement);
        fragment.Accept(collector);
        return collector.Result;
    }

    private sealed class Collector(IReadOnlyDictionary<TSqlStatement, bool> byStatement) : TSqlFragmentVisitor
    {
        private readonly List<(int End, bool? Value, bool Defines)> _enclosing = [];

        public Dictionary<TSqlFragment, bool> Result { get; } = new(ReferenceEqualityComparer.Instance);

        public override void Visit(TSqlFragment fragment)
        {
            if (fragment.StartOffset < 0 || fragment.FragmentLength < 0)
            {
                return;
            }

            while (_enclosing.Count > 0 && fragment.StartOffset >= _enclosing[^1].End)
            {
                _enclosing.RemoveAt(_enclosing.Count - 1);
            }

            if (fragment is TSqlStatement statement)
            {
                _enclosing.Add((
                    fragment.StartOffset + fragment.FragmentLength,
                    byStatement.TryGetValue(statement, out var value) ? value : null,
                    DefinesWithoutRunning(statement)));
            }
            else if (fragment is ScalarExpression
                && _enclosing.LastOrDefault(e => e.Value is not null || e.Defines) is { Defines: false, Value: { } setting })
            {
                Result[fragment] = setting;
            }
        }

        private static bool DefinesWithoutRunning(TSqlStatement statement) =>
            statement is ViewStatementBody or CreateTableStatement or AlterTableStatement or ProcedureStatementBodyBase or TriggerStatementBody;
    }
}
