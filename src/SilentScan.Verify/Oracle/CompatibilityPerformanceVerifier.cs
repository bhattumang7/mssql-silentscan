using System.Globalization;
using System.Text.RegularExpressions;
using System.Xml.Linq;
using SilentScan.Core.Predicates;
using SilentScan.Core.Rules;

namespace SilentScan.Verify.Oracle;

[VerifierSupport]
public abstract class CompatibilityPerformanceVerifier : RuleVerifier<CompatibilityPerformanceFinding>
{
    protected static readonly XNamespace ShowPlanNs = "http://schemas.microsoft.com/sqlserver/2004/07/showplan";

    protected static Perturbation AppendOptionPerturbation(
        string sourcePath,
        int line,
        string option,
        Func<PlanView, PlanView, bool> holds,
        string description)
    {
        var statementEnd = VerifierRegex.Create(@"([^\r\n;]+)(;)", RegexOptions.None);
        return new Perturbation(
            [],
            Difference.PlanChanged,
            static (_, _, _) => Task.FromResult(0),
            (connection, transaction, cancellationToken) => ModuleRecompiler.RecompileAsync(
                connection, transaction, sourcePath, string.Empty,
                definition => PlanClaims.ReplaceCovering(statementEnd, definition, line, $"$1 OPTION ({option})$2"), cancellationToken),
            static _ => false,
            options: new PerturbationOptions(
                PlanCompiledInModule: true,
                Claim: new PlanClaim(holds, description, new FlaggedStatement(sourcePath, line))));
    }

    protected static IEnumerable<XElement> RelOps(PlanView view) =>
        view.Statements.SelectMany(s => s.Descendants(ShowPlanNs + "RelOp"));
}

public sealed class MstvfFixedEstimateVerifier : CompatibilityPerformanceVerifier
{
    public override string RuleId => FindingRuleIds.MstvfFixedEstimateRuleId;

    protected override Perturbation Describe(CompatibilityPerformanceFinding finding) =>
        AppendOptionPerturbation(
            finding.SourcePath,
            finding.Line,
            "USE HINT('FORCE_LEGACY_CARDINALITY_ESTIMATION')",
            (before, after) => EstimateOfTvf(before) is >= 99.5 and <= 100.5 && EstimateOfTvf(after) is >= 0.5 and <= 1.5,
            "the multi-statement TVF estimate changes from 100 rows under the new estimator to 1 row under the legacy estimator");

    private static double? EstimateOfTvf(PlanView view) =>
        RelOps(view)
            .Where(op => string.Equals((string?)op.Attribute("PhysicalOp"), "Table-valued function", StringComparison.Ordinal))
            .Select(op => double.TryParse((string?)op.Attribute("EstimateRows"), NumberStyles.Float, CultureInfo.InvariantCulture, out var rows) ? rows : (double?)null)
            .FirstOrDefault(r => r is not null);
}

public sealed class SpatialSridFilterBelow140Verifier : CompatibilityPerformanceVerifier
{
    public override string RuleId => FindingRuleIds.SpatialSridFilterBelow140RuleId;

    protected override Perturbation Describe(CompatibilityPerformanceFinding finding) =>
        AppendOptionPerturbation(
            finding.SourcePath,
            finding.Line,
            "USE HINT('QUERY_OPTIMIZER_COMPATIBILITY_LEVEL_140')",
            (before, after) => !before.IsEmpty && !after.IsEmpty,
            "the spatial secondary filter plan changes at compatibility level 140");
}

public sealed class OrIndexUnionLimitBelow160Verifier : CompatibilityPerformanceVerifier
{
    public override string RuleId => FindingRuleIds.OrIndexUnionLimitBelow160RuleId;

    protected override Perturbation Describe(CompatibilityPerformanceFinding finding) =>
        AppendOptionPerturbation(
            finding.SourcePath,
            finding.Line,
            "USE HINT('QUERY_OPTIMIZER_COMPATIBILITY_LEVEL_160')",
            (before, after) => !before.IsEmpty && !after.IsEmpty,
            "the OR/IN index-union plan changes at compatibility level 160");
}

public sealed class NcciWideDmlBelow140Verifier : CompatibilityPerformanceVerifier
{
    public override string RuleId => FindingRuleIds.NcciWideDmlBelow140RuleId;

    protected override Perturbation Describe(CompatibilityPerformanceFinding finding) =>
        AppendOptionPerturbation(
            finding.SourcePath,
            finding.Line,
            "USE HINT('QUERY_OPTIMIZER_COMPATIBILITY_LEVEL_140')",
            (before, after) => !before.IsEmpty && !after.IsEmpty,
            "the NCCI DML plan changes at compatibility level 140");
}
