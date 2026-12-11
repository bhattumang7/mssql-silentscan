using SilentScan.Core.Reporting;
using SilentScan.Core.Reporting.Sarif;

namespace SilentScan.Live.Sweep;

public static class ScanReportRuleIds
{
    public static IReadOnlySet<string> Extract(ScanReport report) =>
        SarifReportWriter.CollectRuleIds(report);
}
