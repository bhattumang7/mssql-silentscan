using Microsoft.SqlServer.TransactSql.ScriptDom;
using SilentScan.Core.Catalog;
using SilentScan.Core.Common;
using SilentScan.Core.Optimizer.Cardinality;
using SilentScan.Core.Optimizer.Cascades;
using SilentScan.Core.Optimizer.Costing;
using SilentScan.Core.Optimizer.Engine;
using SilentScan.Core.Optimizer.Ir;

namespace SilentScan.Core.Optimizer.Algebrizer;

public enum EngineDiagnosticCategory
{
    Performance,
    PrecisionAndDataLoss,
    CompatibilityUpgrade,
}

public sealed record EngineDiagnosticFinding(
    EngineDiagnosticCategory Category,
    string RuleCode,
    string Detail,
    string? ObjectName = null);

public static class EngineDiagnosticsScanner
{
    public static IReadOnlyList<EngineDiagnosticFinding> AnalyzeStatement(
        SelectStatement statement,
        DatabaseCatalog catalog,
        int? targetCompatibilityLevel = null,
        string? moduleName = null)
    {
        ArgumentNullException.ThrowIfNull(statement);
        ArgumentNullException.ThrowIfNull(catalog);

        var bound = SqlAlgebrizer.Bind(statement, catalog, moduleName);
        var matched = ComputedColumnMatching.Apply(bound, statement, catalog, moduleName);
        var normalized = QueryNormalizer.Normalize(matched, bound.ColRefs, catalog, hints: bound.QueryHints);
        var findings = new List<EngineDiagnosticFinding>();

        WalkRelOp(normalized, bound.ColRefs, catalog, findings);

        if (targetCompatibilityLevel.HasValue && catalog.CompatibilityLevel != targetCompatibilityLevel.Value)
        {
            var currentCe = CardinalityModelOptions.From(catalog);
            var targetScopedLegacy = catalog.LegacyCardinalityEstimationEnabled ?? (targetCompatibilityLevel.Value < 120);
            var targetEnv = OptimizerEnvironment.From(catalog).Retarget(targetCompatibilityLevel.Value, targetScopedLegacy, ignoreStatementPins: false);
            var targetCatalog = catalog.WithOptimizerEnvironment(targetEnv);
            var targetCe = CardinalityModelOptions.From(targetCatalog);
            var costCtx = CostModelContext.From(catalog);

            var currentPlan = CascadesEngine.OptimizeRelOp(normalized, bound.ColRefs, currentCe, costCtx, hints: bound.QueryHints, catalog: catalog);
            var targetPlan = CascadesEngine.OptimizeRelOp(normalized, bound.ColRefs, targetCe, costCtx, hints: bound.QueryHints, catalog: targetCatalog);

            if (currentPlan.Plan is not null && targetPlan.Plan is not null)
            {
                var curSig = currentPlan.Plan.Signature();
                var tgtSig = targetPlan.Plan.Signature();
                if (!string.Equals(curSig, tgtSig, StringComparison.Ordinal))
                {
                    findings.Add(new EngineDiagnosticFinding(
                        EngineDiagnosticCategory.CompatibilityUpgrade,
                        "plan-shape-changed-on-upgrade",
                        $"Plan shape changes from '{curSig}' to '{tgtSig}' between compat {catalog.CompatibilityLevel} and {targetCompatibilityLevel.Value}."));
                }
                else if (targetPlan.Plan.Cost.SubtreeCost > currentPlan.Plan.Cost.SubtreeCost * 1.25 + 0.01)
                {
                    findings.Add(new EngineDiagnosticFinding(
                        EngineDiagnosticCategory.CompatibilityUpgrade,
                        "plan-cost-regression-on-upgrade",
                        $"Estimated plan cost increases from {currentPlan.Plan.Cost.SubtreeCost:F4} to {targetPlan.Plan.Cost.SubtreeCost:F4} at compat {targetCompatibilityLevel.Value}."));
                }
            }
        }

        return findings;
    }

    private static void WalkRelOp(
        RelOp op,
        ColRefTable colRefs,
        DatabaseCatalog catalog,
        List<EngineDiagnosticFinding> findings)
    {
        switch (op)
        {
            case RelSelect sel:
            {
                InspectPredicateForLostSeekAndUdfs(sel.Predicate, sel.Child, colRefs, catalog, findings);
                InspectScalarForDataLoss(sel.Predicate, colRefs, findings);
                WalkRelOp(sel.Child, colRefs, catalog, findings);
                break;
            }

            case RelProject proj:
            {
                foreach (var assign in proj.Assignments)
                {
                    InspectScalarForDataLoss(assign.Expression, colRefs, findings);
                    if (MergeAndApplyAlgebrizer.ContainsNonInlineableScalarUdf(assign.Expression, catalog))
                    {
                        findings.Add(new EngineDiagnosticFinding(
                            EngineDiagnosticCategory.Performance,
                            "non-inlineable-scalar-udf-in-projection",
                            $"Expression '{colRefs.Get(assign.OutputCol).DebugName}' invokes a non-inlineable scalar UDF."));
                    }
                }

                WalkRelOp(proj.Child, colRefs, catalog, findings);
                break;
            }

            case RelTop top:
            {
                if (top.Child is not RelSort)
                {
                    findings.Add(new EngineDiagnosticFinding(
                        EngineDiagnosticCategory.PrecisionAndDataLoss,
                        "top-without-order-by",
                        "TOP without ORDER BY produces nondeterministic row selection."));
                }

                WalkRelOp(top.Child, colRefs, catalog, findings);
                break;
            }

            case RelSpool spool:
                WalkRelOp(spool.Child, colRefs, catalog, findings);
                break;

            case RelJoin join:
            {
                if (join.ResidualPredicate is not null)
                {
                    InspectScalarForDataLoss(join.ResidualPredicate, colRefs, findings);
                }

                WalkRelOp(join.Left, colRefs, catalog, findings);
                WalkRelOp(join.Right, colRefs, catalog, findings);
                break;
            }

            case RelGroupBy gb:
                WalkRelOp(gb.Child, colRefs, catalog, findings);
                break;

            case RelSort sort:
                WalkRelOp(sort.Child, colRefs, catalog, findings);
                break;

            case RelSequenceProject seq:
                WalkRelOp(seq.Child, colRefs, catalog, findings);
                break;

            case RelUnionAll union:
                WalkRelOp(union.Left, colRefs, catalog, findings);
                WalkRelOp(union.Right, colRefs, catalog, findings);
                break;
        }
    }

    private static void InspectPredicateForLostSeekAndUdfs(
        ScalarOp predicate,
        RelOp child,
        ColRefTable colRefs,
        DatabaseCatalog catalog,
        List<EngineDiagnosticFinding> findings)
    {
        if (MergeAndApplyAlgebrizer.ContainsNonInlineableScalarUdf(predicate, catalog))
        {
            findings.Add(new EngineDiagnosticFinding(
                EngineDiagnosticCategory.Performance,
                "non-inlineable-scalar-udf-in-predicate",
                "Predicate invokes a non-inlineable scalar UDF, forcing per-row evaluation and serial execution."));
        }

        if (child is RelGet get)
        {
            foreach (var index in get.Table.Indexes)
            {
                if (index.IsDisabled || index.KeyColumns.Count == 0)
                {
                    continue;
                }

                var leadingCol = index.KeyColumns[0];
                var binding = get.ColumnBindings.FirstOrDefault(b => string.Equals(b.ColumnName, leadingCol, StringComparison.OrdinalIgnoreCase));
                if (binding is not null
                    && ScalarTypeBinder.HasPlanAffectingImplicitConvertOnColumn(predicate, binding.ColRef, colRefs, catalog.CompatibilityLevel))
                {
                    findings.Add(new EngineDiagnosticFinding(
                        EngineDiagnosticCategory.Performance,
                        "implicit-conversion-prevents-index-seek",
                        $"Implicit conversion on '{get.Table.QualifiedName}.{leadingCol}' prevents index seek on '{index.Name}'.",
                        get.Table.QualifiedName));
                    break;
                }
            }
        }
    }

    private static void InspectScalarForDataLoss(
        ScalarOp expr,
        ColRefTable colRefs,
        List<EngineDiagnosticFinding> findings)
    {
        switch (expr)
        {
            case ScaConvert cv:
            {
                var dom = ValueDomainAnalyzer.Analyze(cv.Child, colRefs);
                var verdict = ValueDomainAnalyzer.EvaluateAssignment(dom, cv.TargetType);
                if (verdict != ValueLossVerdict.Safe)
                {
                    findings.Add(new EngineDiagnosticFinding(
                        EngineDiagnosticCategory.PrecisionAndDataLoss,
                        $"explicit-or-implicit-conversion-{verdict}",
                        $"Conversion to {cv.TargetType.Category} risks {verdict}."));
                }

                InspectScalarForDataLoss(cv.Child, colRefs, findings);
                break;
            }

            case ScaLogical log:
                foreach (var c in log.Children)
                {
                    InspectScalarForDataLoss(c, colRefs, findings);
                }

                break;

            case ScaComp cmp:
                InspectScalarForDataLoss(cmp.Left, colRefs, findings);
                InspectScalarForDataLoss(cmp.Right, colRefs, findings);
                break;

            case ScaCase cs:
                if (cs.Else is not null)
                {
                    InspectScalarForDataLoss(cs.Else, colRefs, findings);
                }

                foreach (var b in cs.Branches)
                {
                    InspectScalarForDataLoss(b.When, colRefs, findings);
                    InspectScalarForDataLoss(b.Then, colRefs, findings);
                }

                break;
        }
    }
}
