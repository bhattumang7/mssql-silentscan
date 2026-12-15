using System.Globalization;
using SilentScan.Core.Predicates;

namespace SilentScan.Core.Reporting;

internal static class CompatibilityPerformanceText
{
    public static string Message(CompatibilityPerformanceFinding finding)
    {
        var level = finding.EffectiveLevel?.ToString(CultureInfo.InvariantCulture) ?? "the current";
        return finding.Kind switch
        {
            CompatibilityPerformanceKind.MstvfFixedEstimate when finding.Cause is { } cause =>
                $"Multi-statement table-valued function {finding.TargetName} is {finding.Estimate} instead of using interleaved execution (actual row count from compatibility level 140) because {cause}.",
            CompatibilityPerformanceKind.MstvfFixedEstimate =>
                $"Multi-statement table-valued function {finding.TargetName} is {finding.Detail} here instead of using interleaved execution (actual row count from compatibility level 140).",
            CompatibilityPerformanceKind.SpatialSridFilterConversion =>
                $"Spatial predicate on {finding.TargetName} converts both spatial values to varbinary(max) per row for the secondary SRID check at compatibility level {level}; compatibility level 140 or query optimizer hotfixes use a direct SRID comparison.",
            CompatibilityPerformanceKind.OrIndexUnionLimitBelow160 =>
                $"{finding.Detail} on {finding.TargetName} exceeds the 64-arm index-union limit below compatibility level 160 (without hotfixes), so the optimizer skips index union; level 160+ allows up to 100 arms.",
            CompatibilityPerformanceKind.NcciWideDmlBelow140 =>
                $"Data modification on {finding.TargetName} maintains its nonclustered columnstore index as a separate wide branch below compatibility level 140; level 140+ allows narrow DML maintenance.",
            _ => throw new ArgumentOutOfRangeException(nameof(finding), finding.Kind, "Unhandled CompatibilityPerformanceKind."),
        };
    }

    public static string Heading(CompatibilityPerformanceKind kind) => kind switch
    {
        CompatibilityPerformanceKind.MstvfFixedEstimate => "Multi-statement TVFs using a fixed row estimate",
        CompatibilityPerformanceKind.SpatialSridFilterConversion => "Spatial SRID secondary filter converting per row",
        CompatibilityPerformanceKind.OrIndexUnionLimitBelow160 => "OR / IN predicates exceeding 64 arms below level 160",
        CompatibilityPerformanceKind.NcciWideDmlBelow140 => "DML on tables with nonclustered columnstore indexes below level 140",
        _ => throw new ArgumentOutOfRangeException(nameof(kind), kind, "Unhandled CompatibilityPerformanceKind."),
    };
}
