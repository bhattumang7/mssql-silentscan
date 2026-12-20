using Microsoft.SqlServer.TransactSql.ScriptDom;
using SilentScan.Core.Catalog;
using SilentScan.Core.Lineage;
using SilentScan.Core.Parsing;

namespace SilentScan.Core.Predicates;

public static class WindowFrameScanner
{
    public static IReadOnlyList<WindowFrameFinding> Scan(SqlParseResult parseResult)
    {
        var rule = CreateRule(parseResult.SourcePath);
        var walker = new ModuleWalker(parseResult.SourcePath, new DatabaseCatalog(), EmptyResolvedViews, rules: [rule]);
        parseResult.Fragment.Accept(walker);
    return Harvest(rule);
    }
    internal static Rule CreateRule(string sourcePath) => new(sourcePath);

    internal static IReadOnlyList<WindowFrameFinding> Harvest(Rule rule) =>
            [
            .. rule.Findings
                .OrderBy(f => f.Kind)
                .ThenBy(f => f.SourcePath, StringComparer.Ordinal)
                .ThenBy(f => f.Line)
                .ThenBy(f => f.Column),
        ];


    private static readonly IReadOnlyDictionary<string, ResolvedRelation> EmptyResolvedViews = new Dictionary<string, ResolvedRelation>();

    private static readonly HashSet<string> FrameIncapableFunctions = new(StringComparer.OrdinalIgnoreCase)
    {
        "ROW_NUMBER",
        "RANK",
        "DENSE_RANK",
        "NTILE",
        "LAG",
        "LEAD",
        "PERCENT_RANK",
        "CUME_DIST",
    };

    internal sealed class Rule(string sourcePath) : IModuleRule
    {
        public List<WindowFrameFinding> Findings { get; } = [];

        public void OnEnterQuerySpecificationScope(QuerySpecification node, ScopeChain scopeChain, ModuleWalker walker)
        {
            if (node.WindowClause is not { WindowDefinition: { Count: > 0 } definitions })
            {
                return;
            }

            foreach (var definition in definitions)
            {
                InspectExplicitFrame(definition.WindowFrameClause, walker);
            }

            var byName = new Dictionary<string, WindowDefinition>(StringComparer.OrdinalIgnoreCase);
            foreach (var def in definitions)
            {
                byName[def.WindowName.Value] = def;
            }

            var unframed = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var def in definitions)
            {
                var hasOrderBy = false;
                var hasFrame = false;
                var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                WindowDefinition? current = def;
                while (current is not null && seen.Add(current.WindowName.Value))
                {
                    hasOrderBy |= current.OrderByClause is not null;
                    hasFrame |= current.WindowFrameClause is not null;
                    current = current.RefWindowName is { Value: var refName } && byName.TryGetValue(refName, out var parent)
                        ? parent
                        : null;
                }

                if (hasOrderBy && !hasFrame)
                {
                    unframed.Add(def.WindowName.Value);
                }
            }

            if (unframed.Count == 0)
            {
                return;
            }

            var collector = new NamedOverCollector();
            foreach (var element in node.SelectElements)
            {
                element.Accept(collector);
            }

            node.OrderByClause?.Accept(collector);

            foreach (var call in collector.Calls)
            {
                if (call.OverClause is { WindowName: { } name, OrderByClause: null, WindowFrameClause: null } over
                    && unframed.Contains(name.Value)
                    && !FrameIncapableFunctions.Contains(call.FunctionName?.Value ?? string.Empty))
                {
                    AddImplicit(over, walker, $"OVER ({name.Value} ROWS UNBOUNDED PRECEDING)");
                }
            }
        }

        private const int FirstSpilledSlidingPreceding = 9999;

        private const int FirstSpilledOffset = 10000;

        private void InspectExplicitFrame(WindowFrameClause? frame, ModuleWalker walker)
        {
            if (frame is null || IsWholePartition(frame))
            {
                return;
            }

            if (frame.WindowFrameType == WindowFrameType.Range)
            {
                Add(WindowFrameFindingKind.ExplicitRangeFrame, frame, walker, "ROWS" + TextOf(frame)["RANGE".Length..]);
            }
            else if (SpillsBySize(frame))
            {
                Add(WindowFrameFindingKind.LargeRowsFrame, frame, walker, "ROWS 1 PRECEDING");
            }
        }

        private static bool IsWholePartition(WindowFrameClause frame) =>
            frame.Top.WindowDelimiterType == WindowDelimiterType.UnboundedPreceding
            && frame.Bottom?.WindowDelimiterType == WindowDelimiterType.UnboundedFollowing;

        private static bool SpillsBySize(WindowFrameClause frame)
        {
            if (frame.Bottom?.WindowDelimiterType == WindowDelimiterType.UnboundedFollowing)
            {
                return OffsetOf(frame.Top) >= FirstSpilledOffset;
            }

            var upper = frame.Bottom;
            if (upper is not null && OffsetOf(upper) >= FirstSpilledOffset
                && (upper.WindowDelimiterType == WindowDelimiterType.ValueFollowing
                    || frame.Top.WindowDelimiterType == WindowDelimiterType.UnboundedPreceding))
            {
                return true;
            }

            if (frame.Top.WindowDelimiterType == WindowDelimiterType.ValuePreceding
                && upper?.WindowDelimiterType == WindowDelimiterType.ValuePreceding)
            {
                return OffsetOf(frame.Top) >= FirstSpilledOffset;
            }

            return frame.Top.WindowDelimiterType == WindowDelimiterType.ValuePreceding
                && OffsetOf(frame.Top) >= FirstSpilledSlidingPreceding
                && upper?.WindowDelimiterType is null or WindowDelimiterType.CurrentRow or WindowDelimiterType.ValueFollowing;
        }

        private static long OffsetOf(WindowDelimiter delimiter) =>
            delimiter.OffsetValue is IntegerLiteral literal
            && long.TryParse(literal.Value, System.Globalization.CultureInfo.InvariantCulture, out var offset)
                ? offset
                : 0;

        private void AddImplicit(OverClause over, ModuleWalker walker, string replacement) =>
            Findings.Add(new WindowFrameFinding(
                WindowFrameFindingKind.ImplicitDefaultRangeFrame, sourcePath, over.StartLine, over.StartColumn,
                RewritableFragmentText: TextOf(over),
                FragmentOffsetInModule: walker.OffsetInCurrentModule(over),
                ReplacementFragmentText: replacement));

        private void Add(WindowFrameFindingKind kind, WindowFrameClause frame, ModuleWalker walker, string replacement) =>
            Findings.Add(new WindowFrameFinding(
                kind, sourcePath, frame.StartLine, frame.StartColumn,
                RewritableFragmentText: TextOf(frame),
                FragmentOffsetInModule: walker.OffsetInCurrentModule(frame),
                ReplacementFragmentText: replacement));

        private static string TextOf(TSqlFragment fragment)
        {
            var next = fragment.LastTokenIndex + 1;
            while (fragment.ScriptTokenStream[next].TokenType == TSqlTokenType.WhiteSpace)
            {
                next++;
            }

            var last = fragment.ScriptTokenStream[next].Text.Equals("ROW", StringComparison.OrdinalIgnoreCase) ? next : fragment.LastTokenIndex;
            return GlobalReadAfterResetDetector.TokenRun(fragment.ScriptTokenStream, fragment.FirstTokenIndex, last);
        }

        public void OnEnterFunctionCall(FunctionCall node, ModuleWalker walker)
        {
            InspectDistantRowOffset(node, walker);

            if (!FrameIncapableFunctions.Contains(node.FunctionName?.Value ?? string.Empty))
            {
                InspectExplicitFrame(node.OverClause?.WindowFrameClause, walker);
            }

            if (node.OverClause is not { OrderByClause: not null } overClause
                || FrameIncapableFunctions.Contains(node.FunctionName?.Value ?? string.Empty))
            {
                return;
            }

            if (overClause.WindowFrameClause is null)
            {
                var text = TextOf(overClause);
                AddImplicit(overClause, walker, text[..^1] + " ROWS UNBOUNDED PRECEDING)");
            }
        }

        private void InspectDistantRowOffset(FunctionCall node, ModuleWalker walker)
        {
            if (node.OverClause is null
                || node.Parameters.Count < 2
                || !(node.FunctionName.Value.Equals("LAG", StringComparison.OrdinalIgnoreCase) || node.FunctionName.Value.Equals("LEAD", StringComparison.OrdinalIgnoreCase)))
            {
                return;
            }

            var offset = node.Parameters[1];
            var reads = new RunTimeOffsetFinder();
            offset.Accept(reads);
            var distant = offset is IntegerLiteral literal
                && long.TryParse(literal.Value, System.Globalization.CultureInfo.InvariantCulture, out var rows)
                && rows >= FirstSpilledOffset;
            if (!reads.Found && !distant)
            {
                return;
            }

            var text = GlobalReadAfterResetDetector.TextOf(node, node);
            var start = offset.StartOffset - node.StartOffset;
            Findings.Add(new WindowFrameFinding(
                WindowFrameFindingKind.LargeRowsFrame, sourcePath, node.StartLine, node.StartColumn,
                RewritableFragmentText: text,
                FragmentOffsetInModule: walker.OffsetInCurrentModule(node),
                ReplacementFragmentText: string.Concat(text.AsSpan(0, start), "1", text.AsSpan(start + offset.FragmentLength))));
        }

        private sealed class RunTimeOffsetFinder : TSqlFragmentVisitor
        {
            public bool Found { get; private set; }

            public override void Visit(VariableReference node) => Found = true;

            public override void Visit(ColumnReferenceExpression node) => Found = true;
        }

        private sealed class NamedOverCollector : TSqlFragmentVisitor
        {
            public List<FunctionCall> Calls { get; } = [];

            public override void ExplicitVisit(QuerySpecification node)
            {
                _ = node;
            }

            public override void ExplicitVisit(FunctionCall node)
            {
                if (node.OverClause?.WindowName is not null)
                {
                    Calls.Add(node);
                }

                base.ExplicitVisit(node);
            }
        }
    }
}
