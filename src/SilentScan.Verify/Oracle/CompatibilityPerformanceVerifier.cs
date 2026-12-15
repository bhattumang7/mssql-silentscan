using System.Text.RegularExpressions;
using SilentScan.Core.Predicates;
using SilentScan.Core.Rules;

namespace SilentScan.Verify.Oracle;

[VerifierSupport]
public abstract class CompatibilityPerformanceVerifier : RuleVerifier<CompatibilityPerformanceFinding>
{
    protected static Perturbation AppendOptionPerturbation(
        string sourcePath,
        int line,
        string option,
        Func<PlanView, PlanView, bool> holds,
        string description)
    {
        var statementEnd = VerifierRegex.Create(@"([^\r\n;]+?)(\s+OPTION\s*\(USE HINT\('+[A-Z0-9_]+'+\)\))?(;)", RegexOptions.None);
        return new Perturbation(
            [],
            Difference.PlanChanged,
            static (_, _, _) => Task.FromResult(0),
            (connection, transaction, cancellationToken) => ModuleRecompiler.RecompileAsync(
                connection, transaction, sourcePath, string.Empty,
                definition => PlanClaims.ReplaceCovering(statementEnd, definition, line, $"$1 OPTION ({option})$3"), cancellationToken),
            static _ => false,
            options: new PerturbationOptions(
                PlanCompiledInModule: true,
                Claim: new PlanClaim(holds, description, new FlaggedStatement(sourcePath, line))));
    }

    protected static string LastPart(string name, int fromEnd = 0) => name.Split('.')[^(fromEnd + 1)];
}

public sealed class MstvfFixedEstimateVerifier : CompatibilityPerformanceVerifier
{
    private const string LegacyHintName = "'FORCE_LEGACY_CARDINALITY_ESTIMATION'";

    private const string LegacyHint = $"USE HINT({LegacyHintName})";

    public override string RuleId => FindingRuleIds.MstvfFixedEstimateRuleId;

    protected override Perturbation Describe(CompatibilityPerformanceFinding finding)
    {
        var withUseHint = VerifierRegex.Create(@"(OPTION\s*\((?:[^()]|\([^()]*\))*?USE\s+HINT\s*\([^()]*)\)", RegexOptions.None);
        var withOptions = VerifierRegex.Create(@"([^\r\n;]+?)\s+OPTION\s*\(((?:[^()]|\([^()]*\))*)\)(;)", RegexOptions.None);
        var withoutOptions = VerifierRegex.Create(@"([^\r\n;]+?)(;)", RegexOptions.None);
        var function = LastPart(finding.TargetName);
        return new Perturbation(
            [],
            Difference.PlanChanged,
            static (_, _, _) => Task.FromResult(0),
            (connection, transaction, cancellationToken) => ModuleRecompiler.RecompileAsync(
                connection, transaction, finding.SourcePath, string.Empty,
                definition => AddLegacyEstimator(definition, finding.Line, withUseHint, withOptions, withoutOptions), cancellationToken),
            static _ => false,
            options: new PerturbationOptions(
                PlanCompiledInModule: true,
                Claim: new PlanClaim(
                    (before, after) => before.TableFunctionEstimate(function) is (>= 0.5 and <= 1.5) or (>= 99.5 and <= 100.5)
                        && after.TableFunctionEstimate(function) is >= 0.5 and <= 1.5,
                    "the multi-statement TVF is estimated at the fixed guess of 100 rows, or 1 row under the legacy estimator",
                    new FlaggedStatement(finding.SourcePath, finding.Line))));
    }

    private static string AddLegacyEstimator(string definition, int line, Regex withUseHint, Regex withOptions, Regex withoutOptions)
    {
        var merged = PlanClaims.ReplaceCovering(withUseHint, definition, line, $"$1, {LegacyHintName})");
        if (!string.Equals(merged, definition, StringComparison.Ordinal))
        {
            return merged;
        }

        var extended = PlanClaims.ReplaceCovering(withOptions, definition, line, $"$1 OPTION ($2, {LegacyHint})$3");
        return string.Equals(extended, definition, StringComparison.Ordinal)
            ? PlanClaims.ReplaceCovering(withoutOptions, definition, line, $"$1 OPTION ({LegacyHint})$2")
            : extended;
    }
}

public sealed class SpatialSridFilterBelow140Verifier : CompatibilityPerformanceVerifier
{
    private const string SridMatch = "SridMatch(";

    public override string RuleId => FindingRuleIds.SpatialSridFilterBelow140RuleId;

    protected override Perturbation Describe(CompatibilityPerformanceFinding finding)
    {
        var table = LastPart(finding.TargetName, 1);
        var column = LastPart(finding.TargetName);
        return AppendOptionPerturbation(
            finding.SourcePath,
            finding.Line,
            "USE HINT('QUERY_OPTIMIZER_COMPATIBILITY_LEVEL_140')",
            (before, after) => before.AccessesOf(table) > 0
                && before.Evaluates("varbinary(max)", column) && !before.Evaluates(SridMatch, column)
                && after.Evaluates(SridMatch, column),
            "the spatial secondary filter compares converted SRID bytes until compatibility level 140");
    }
}

public sealed class OrIndexUnionLimitBelow160Verifier : CompatibilityPerformanceVerifier
{
    public override string RuleId => FindingRuleIds.OrIndexUnionLimitBelow160RuleId;

    protected override Perturbation Describe(CompatibilityPerformanceFinding finding)
    {
        var table = LastPart(finding.TargetName);
        return AppendOptionPerturbation(
            finding.SourcePath,
            finding.Line,
            "USE HINT('QUERY_OPTIMIZER_COMPATIBILITY_LEVEL_160')",
            (before, after) => before.ScansTable(table) && !after.ScansTable(table) && after.AccessesOf(table) > 1,
            "the OR arms are answered by a scan until compatibility level 160 and by an index union from it");
    }
}

public sealed class NcciWideDmlBelow140Verifier : CompatibilityPerformanceVerifier
{
    public override string RuleId => FindingRuleIds.NcciWideDmlBelow140RuleId;

    protected override Perturbation Describe(CompatibilityPerformanceFinding finding)
    {
        var table = LastPart(finding.TargetName);
        return AppendOptionPerturbation(
            finding.SourcePath,
            finding.Line,
            "USE HINT('QUERY_OPTIMIZER_COMPATIBILITY_LEVEL_140')",
            (before, after) => before.HasSeparateColumnstoreWrite(table) && !after.IsEmpty && !after.HasSeparateColumnstoreWrite(table),
            "the nonclustered columnstore index is maintained by its own operator until compatibility level 140");
    }
}
