using System.Globalization;
using Microsoft.SqlServer.TransactSql.ScriptDom;
using SilentScan.Core.Parsing;

namespace SilentScan.Core.Common;

internal static class StatementHints
{
    private const string CompatibilityLevelPrefix = "QUERY_OPTIMIZER_COMPATIBILITY_LEVEL_";

    private const int QueryOptimizerHotfixesTraceFlag = 4199;

    private const int EngineMajorVersionToLevelFactor = 10;

    private static readonly int[] HonouredCompatibilityLevels = [100, 110, 120, 130, 140, 150, 160, 170];

    public static bool UsesHint(IList<OptimizerHint> hints, string hintName) =>
        UseHints(hints).Any(hint => string.Equals(hint, hintName, StringComparison.OrdinalIgnoreCase));

    public static bool EnablesQueryOptimizerHotfixes(IList<OptimizerHint> hints) =>
        UsesHint(hints, "ENABLE_QUERY_OPTIMIZER_HOTFIXES")
        || QueryTraceOnFlags(hints).Contains(QueryOptimizerHotfixesTraceFlag);

    public static bool ForcesLegacyCardinalityEstimation(IList<OptimizerHint> hints) =>
        UsesHint(hints, "FORCE_LEGACY_CARDINALITY_ESTIMATION");

    public static bool ForcesDefaultCardinalityEstimation(IList<OptimizerHint> hints) =>
        UsesHint(hints, "FORCE_DEFAULT_CARDINALITY_ESTIMATION");

    public static IReadOnlySet<int> QueryTraceOnFlags(IList<OptimizerHint> hints) =>
        hints.OfType<LiteralOptimizerHint>()
            .Where(hint => hint.HintKind == OptimizerHintKind.QueryTraceOn)
            .Select(hint => int.TryParse(hint.Value?.Value, NumberStyles.None, CultureInfo.InvariantCulture, out var flag) ? flag : -1)
            .Where(flag => flag >= 0)
            .ToHashSet();

    public static IList<OptimizerHint>? ParseHintText(string hintText)
    {
        if (hintText.TrimStart().StartsWith("<ShowPlanXML", StringComparison.OrdinalIgnoreCase))
        {
            return [new LiteralOptimizerHint { HintKind = OptimizerHintKind.UsePlan, Value = new StringLiteral { Value = hintText } }];
        }

        var parsed = SqlScriptParser.ParseText("hint-text.sql", "SELECT 1 " + hintText);
        return !parsed.HasErrors
            && parsed.Fragment is TSqlScript { Batches: [{ Statements: [SelectStatement select] }] }
                ? select.OptimizerHints
                : null;
    }

    public static bool LimitsDegreeOfParallelismToOne(IList<OptimizerHint> hints) =>
        hints.OfType<LiteralOptimizerHint>().Any(hint =>
            hint.HintKind == OptimizerHintKind.MaxDop
            && int.TryParse(hint.Value?.Value, NumberStyles.None, CultureInfo.InvariantCulture, out var degree)
            && degree == 1);

    public static bool SetsDegreeOfParallelism(IList<OptimizerHint> hints) =>
        hints.OfType<LiteralOptimizerHint>().Any(hint => hint.HintKind == OptimizerHintKind.MaxDop);

    public static int? MaxDopValue(IList<OptimizerHint> hints)
    {
        foreach (var hint in hints.OfType<LiteralOptimizerHint>())
        {
            if (hint.HintKind == OptimizerHintKind.MaxDop
                && int.TryParse(hint.Value?.Value, NumberStyles.None, CultureInfo.InvariantCulture, out var degree))
            {
                return degree;
            }
        }

        return null;
    }

    public static bool DisablesParameterSniffing(IList<OptimizerHint> hints) =>
        UsesHint(hints, "DISABLE_PARAMETER_SNIFFING")
        || hints.OfType<OptimizeForOptimizerHint>().Any(hint => hint.IsForUnknown);

    public static bool OptimizesForUnknownGlobally(IList<OptimizerHint> hints) =>
        hints.OfType<OptimizeForOptimizerHint>().Any(hint => hint.IsForUnknown);

    public static bool OptimizesForVariable(IList<OptimizerHint> hints, string variableName) =>
        hints.OfType<OptimizeForOptimizerHint>()
            .SelectMany(hint => hint.Pairs)
            .Any(pair => string.Equals(pair.Variable.Name, variableName, StringComparison.OrdinalIgnoreCase));

    public static bool OptimizesForUnknown(IList<OptimizerHint> hints, string variableName) =>
        DisablesParameterSniffing(hints)
        || hints.OfType<OptimizeForOptimizerHint>()
            .SelectMany(hint => hint.Pairs)
            .Any(pair => pair.Value is null && string.Equals(pair.Variable.Name, variableName, StringComparison.OrdinalIgnoreCase));

    public static bool BlocksPlanVariants(IList<OptimizerHint> hints, string parameterName) =>
        DisablesParameterSniffing(hints)
        || hints.OfType<OptimizeForOptimizerHint>()
            .SelectMany(hint => hint.Pairs)
            .Any(pair => pair.Value is null || string.Equals(pair.Variable.Name, parameterName, StringComparison.OrdinalIgnoreCase));

    public static int? CompatibilityLevelOverride(IList<OptimizerHint> hints, int? engineMajorVersion = null) =>
        UseHints(hints)
            .Select(ParseCompatibilityLevel)
            .Where(level => level is { } value && HonouredCompatibilityLevels.Contains(value))
            .Select(level => engineMajorVersion is { } major ? Math.Min(level!.Value, major * EngineMajorVersionToLevelFactor) : level)
            .Min();

    private static IEnumerable<string> UseHints(IList<OptimizerHint> hints) =>
        hints.OfType<UseHintList>().SelectMany(list => list.Hints).Select(hint => hint.Value);

    private static int? ParseCompatibilityLevel(string hint) =>
        hint.StartsWith(CompatibilityLevelPrefix, StringComparison.OrdinalIgnoreCase)
        && int.TryParse(hint.AsSpan(CompatibilityLevelPrefix.Length), NumberStyles.None, CultureInfo.InvariantCulture, out var level)
            ? level
            : null;
}
