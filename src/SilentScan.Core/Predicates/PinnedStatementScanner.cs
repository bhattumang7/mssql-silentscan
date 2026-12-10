using Microsoft.SqlServer.TransactSql.ScriptDom;
using SilentScan.Core.Catalog;
using SilentScan.Core.Common;
using SilentScan.Core.Parsing;

namespace SilentScan.Core.Predicates;

public sealed record PinnedStatementInfo(
    string SourcePath,
    int Line,
    int Column,
    HintSource HintSource,
    int? PinnedLevel,
    CardinalityEstimator? PinnedEstimator,
    bool WillBlockTarget,
    string PinDescription);

public static class PinnedStatementScanner
{
    public static IReadOnlyList<PinnedStatementInfo> Scan(
        IEnumerable<SqlParseResult> parseResults,
        DatabaseCatalog catalog,
        int? targetCompatibilityLevel,
        bool? targetLegacyCardinalityEstimation,
        IReadOnlyList<ParsedDynamicSqlUnit>? dynamicSqlUnits = null)
    {
        var environment = OptimizerEnvironment.From(catalog);
        var findings = new List<PinnedStatementInfo>();
        foreach (var parseResult in parseResults)
        {
            var visitor = new StatementPinVisitor(parseResult.SourcePath, environment, targetCompatibilityLevel, targetLegacyCardinalityEstimation, findings);
            parseResult.Fragment.Accept(visitor);
        }

        if (dynamicSqlUnits is { Count: > 0 })
        {
            foreach (var unit in dynamicSqlUnits)
            {
                if (unit.ParseResult.Fragment is not TSqlFragment fragment)
                {
                    continue;
                }

                var unitFindings = new List<PinnedStatementInfo>();
                var visitor = new StatementPinVisitor(
                    unit.ParseResult.SourcePath,
                    environment,
                    targetCompatibilityLevel,
                    targetLegacyCardinalityEstimation,
                    unitFindings,
                    unit.ModuleName);
                fragment.Accept(visitor);
                foreach (var finding in unitFindings)
                {
                    var mapped = unit.MapSpan(finding.Line, finding.Column);
                    findings.Add(finding with { SourcePath = mapped.SourcePath, Line = mapped.Line, Column = mapped.Column });
                }
            }
        }

        return
        [
            .. findings
                .Distinct()
                .OrderBy(f => f.SourcePath, StringComparer.Ordinal)
                .ThenBy(f => f.Line)
                .ThenBy(f => f.Column),
        ];
    }

    private sealed class StatementPinVisitor(
        string sourcePath,
        OptimizerEnvironment environment,
        int? targetLevel,
        bool? targetLegacyCe,
        List<PinnedStatementInfo> findings,
        string? initialModuleName = null) : TSqlFragmentVisitor
    {
        private string? _moduleName = initialModuleName;

        public override void ExplicitVisit(CreateProcedureStatement node) => VisitModule(node.ProcedureReference.Name, () => node.AcceptChildren(this));

        public override void ExplicitVisit(AlterProcedureStatement node) => VisitModule(node.ProcedureReference.Name, () => node.AcceptChildren(this));

        public override void ExplicitVisit(CreateOrAlterProcedureStatement node) => VisitModule(node.ProcedureReference.Name, () => node.AcceptChildren(this));

        public override void ExplicitVisit(CreateFunctionStatement node) => VisitModule(node.Name, () => node.AcceptChildren(this));

        public override void ExplicitVisit(AlterFunctionStatement node) => VisitModule(node.Name, () => node.AcceptChildren(this));

        public override void ExplicitVisit(CreateOrAlterFunctionStatement node) => VisitModule(node.Name, () => node.AcceptChildren(this));

        public override void ExplicitVisit(CreateViewStatement node) => VisitModule(node.SchemaObjectName, () => node.AcceptChildren(this));

        public override void ExplicitVisit(AlterViewStatement node) => VisitModule(node.SchemaObjectName, () => node.AcceptChildren(this));

        public override void ExplicitVisit(CreateOrAlterViewStatement node) => VisitModule(node.SchemaObjectName, () => node.AcceptChildren(this));

        public override void ExplicitVisit(CreateTriggerStatement node) => VisitModule(node.Name, () => node.AcceptChildren(this));

        public override void ExplicitVisit(AlterTriggerStatement node) => VisitModule(node.Name, () => node.AcceptChildren(this));

        public override void ExplicitVisit(CreateOrAlterTriggerStatement node) => VisitModule(node.Name, () => node.AcceptChildren(this));

        public override void ExplicitVisit(SelectStatement node)
        {
            InspectStatement(node, node.OptimizerHints);
            node.AcceptChildren(this);
        }

        public override void ExplicitVisit(InsertStatement node)
        {
            InspectStatement(node, node.OptimizerHints);
            node.AcceptChildren(this);
        }

        public override void ExplicitVisit(UpdateStatement node)
        {
            InspectStatement(node, node.OptimizerHints);
            node.AcceptChildren(this);
        }

        public override void ExplicitVisit(DeleteStatement node)
        {
            InspectStatement(node, node.OptimizerHints);
            node.AcceptChildren(this);
        }

        public override void ExplicitVisit(MergeStatement node)
        {
            InspectStatement(node, node.OptimizerHints);
            node.AcceptChildren(this);
        }

        private static readonly string[] BlockingFeatureUseHints =
        [
            "DISABLE_TSQL_SCALAR_UDF_INLINING",
            "DISABLE_DEFERRED_COMPILATION_TV",
            "DISABLE_INTERLEAVED_EXECUTION_TVF",
            "DISALLOW_BATCH_MODE",
            "DISABLE_BATCH_MODE_ON_ROWSTORE",
            "ASSUME_FULL_INDEPENDENCE_FOR_FILTER_ESTIMATES",
            "ASSUME_MIN_SELECTIVITY_FOR_FILTER_ESTIMATES",
            "ASSUME_JOIN_PREDICATE_DEPENDS_ON_FILTERS",
            "DISABLE_CE_FEEDBACK",
            "DISABLE_CE_FEEDBACK_FOR_EXPRESSIONS",
            "DISABLE_DOP_FEEDBACK",
            "DISABLE_BATCH_MODE_MEMORY_GRANT_FEEDBACK",
            "DISABLE_ROW_MODE_MEMORY_GRANT_FEEDBACK",
            "DISABLE_MEMORY_GRANT_FEEDBACK_PERCENTILE_GRANT",
            "DISABLE_MEMORY_GRANT_FEEDBACK_PERSISTENCE",
            "DISABLE_OPTIMIZED_PLAN_FORCING",
            "DISABLE_OPTIONAL_PARAMETER_OPTIMIZATION",
            "DISABLE_PARAMETER_SENSITIVE_PLAN",
            "DISABLE_PARAMETER_SNIFFING",
        ];

        private static readonly int[] BlockingFeatureTraceFlags = [4136, 8727, 9471, 9472, 9476, 11005, 11033, 11034, 11041, 11042];

        private void InspectStatement(TSqlFragment node, IList<OptimizerHint> inlineHints)
        {
            var model = environment.ForStatement(node, inlineHints, _moduleName);
            var featurePinDescriptions = CollectFeaturePinDescriptions(model);
            if (!model.PinsOptimizerLevel && !model.PinsEstimator && featurePinDescriptions.Count == 0 && model.Source is HintSource.Inline)
            {
                return;
            }

            var levelHintDisabled = model.TraceFlagActive(11041) == Knowledge.Yes;
            var pinnedEstimatorAtTarget = model.PinnedEstimatorAt(targetLevel);
            var willBlockTarget =
                (!levelHintDisabled && model.PinnedOptimizerLevel is { } pinnedLevel && targetLevel is { } target && pinnedLevel != target)
                || (pinnedEstimatorAtTarget is { } pinnedEst && targetLegacyCe is { } targetLegacy
                    && (pinnedEst == CardinalityEstimator.Legacy) != targetLegacy)
                || featurePinDescriptions.Count > 0;

            findings.Add(new PinnedStatementInfo(
                sourcePath,
                node.StartLine,
                node.StartColumn,
                model.Source,
                model.PinnedOptimizerLevel,
                model.PinnedEstimator,
                willBlockTarget,
                DescribePin(model, featurePinDescriptions)));
        }

        private static List<string> CollectFeaturePinDescriptions(StatementOptimizerModel model)
        {
            var descriptions = new List<string>();
            foreach (var hint in BlockingFeatureUseHints)
            {
                if (StatementHints.UsesHint(model.EffectiveHints, hint))
                {
                    descriptions.Add(hint);
                }
            }

            var flags = StatementHints.QueryTraceOnFlags(model.EffectiveHints);
            foreach (var flag in BlockingFeatureTraceFlags)
            {
                if (flags.Contains(flag))
                {
                    descriptions.Add($"QUERYTRACEON {flag}");
                }
            }

            return descriptions;
        }

        private static string DescribePin(StatementOptimizerModel model, List<string> featurePinDescriptions)
        {
            var parts = new List<string>();
            if (model.PinnedOptimizerLevel is { } level)
            {
                parts.Add($"QUERY_OPTIMIZER_COMPATIBILITY_LEVEL_{level}");
            }

            if (model.PinnedEstimator is { } estimator)
            {
                if (StatementHints.ForcesLegacyCardinalityEstimation(model.EffectiveHints))
                {
                    parts.Add("FORCE_LEGACY_CARDINALITY_ESTIMATION");
                }
                else if (StatementHints.ForcesDefaultCardinalityEstimation(model.EffectiveHints))
                {
                    parts.Add("FORCE_DEFAULT_CARDINALITY_ESTIMATION");
                }
                else
                {
                    var flags = StatementHints.QueryTraceOnFlags(model.EffectiveHints);
                    parts.Add(flags.Contains(9481) ? "QUERYTRACEON 9481" : "QUERYTRACEON 2312");
                }
            }

            parts.AddRange(featurePinDescriptions);

            if (parts.Count == 0)
            {
                parts.Add("plan-pinned hint");
            }

            var sourceLabel = model.Source switch
            {
                HintSource.QueryStore => "Query Store hint",
                HintSource.PlanGuide => "plan guide",
                _ => "inline",
            };
            return $"{string.Join(", ", parts)} ({sourceLabel})";
        }

        private void VisitModule(SchemaObjectName? name, Action visitChildren)
        {
            var previous = _moduleName;
            _moduleName = name is null ? null : SchemaObjectNameHelper.Qualify(name);
            try
            {
                visitChildren();
            }
            finally
            {
                _moduleName = previous;
            }
        }
    }
}
