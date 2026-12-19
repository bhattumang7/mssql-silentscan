using Microsoft.SqlServer.TransactSql.ScriptDom;
using SilentScan.Core.Catalog;
using SilentScan.Core.Lineage;
using SilentScan.Core.Parsing;
using SilentScan.Core.Rules;

namespace SilentScan.Core.Predicates;

public static class DateFirstDependentWeekFunctionScanner
{
    private static readonly HashSet<string> WeekdayParts = new(StringComparer.OrdinalIgnoreCase) { "weekday", "dw", "w" };

    private static readonly HashSet<string> WeekTruncationParts = new(StringComparer.OrdinalIgnoreCase) { "week", "wk", "ww" };

    private static readonly IReadOnlyDictionary<string, ResolvedRelation> EmptyResolvedViews = new Dictionary<string, ResolvedRelation>();

    public static IReadOnlyList<DateFirstDependentWeekFunctionFinding> Scan(SqlParseResult parseResult, DatabaseCatalog? catalog = null)
    {
        var rule = CreateRule(parseResult.SourcePath);
        var walker = new ModuleWalker(parseResult.SourcePath, catalog ?? new DatabaseCatalog(), EmptyResolvedViews, rules: [rule]);
        parseResult.Fragment.Accept(walker);
        return Harvest(rule);
    }

    internal static Rule CreateRule(string sourcePath) => new(sourcePath);

    internal static IReadOnlyList<DateFirstDependentWeekFunctionFinding> Harvest(Rule rule) =>
        [
            .. rule.Findings
                .OrderBy(f => f.SourcePath, StringComparer.Ordinal)
                .ThenBy(f => f.Line)
                .ThenBy(f => f.Column),
        ];

    internal sealed class Rule(string sourcePath) : IModuleRule
    {
        private bool _firstDayPinned;

        public List<DateFirstDependentWeekFunctionFinding> Findings { get; } = [];

        public void OnEnterProcedureOrFunctionBody(ProcedureStatementBodyBase node, ModuleWalker walker) => _firstDayPinned = false;

        public void OnEnterTSqlBatch(TSqlBatch node, ModuleWalker walker) => _firstDayPinned = false;

        public void OnEnterSetCommandStatement(SetCommandStatement node, ModuleWalker walker)
        {
            if (node.Commands.OfType<GeneralSetCommand>().Any(c => c.CommandType is GeneralSetCommandType.DateFirst or GeneralSetCommandType.Language))
            {
                _firstDayPinned = true;
            }
        }

        public void OnEnterFunctionCall(FunctionCall node, ModuleWalker walker)
        {
            if (_firstDayPinned
                || node.CallTarget is not null
                || node.Parameters.Count < 2
                || WriteLossClassifier.DatePartName(node.Parameters[0]) is not { } datePart)
            {
                return;
            }

            var name = node.FunctionName.Value;
            var dependent = (name.Equals("DATEPART", StringComparison.OrdinalIgnoreCase) && WeekdayParts.Contains(datePart))
                || (name.Equals("DATETRUNC", StringComparison.OrdinalIgnoreCase) && WeekTruncationParts.Contains(datePart));
            if (dependent)
            {
                Findings.Add(new DateFirstDependentWeekFunctionFinding(name.ToUpperInvariant(), datePart, sourcePath, node.StartLine, node.StartColumn));
            }
        }

        public void OnEnterOdbcFunctionCall(OdbcFunctionCall node, ModuleWalker walker)
        {
            if (_firstDayPinned || !node.Name.Value.Equals("DAYOFWEEK", StringComparison.OrdinalIgnoreCase))
            {
                return;
            }

            Findings.Add(new DateFirstDependentWeekFunctionFinding("DAYOFWEEK", "weekday", sourcePath, node.StartLine, node.StartColumn));
        }
    }
}
